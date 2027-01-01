using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.External;
using RDCore.Runtime.Execution.Frames;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.Runtime.Semantics.Expressions;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.Runtime.Semantics.Literals;
using RDCore.Runtime.Semantics.Operators;
using RDCore.Runtime.Semantics.Precompiler;
using RDCore.SDK;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Errors.Abstract;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Meta;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using RDCore.SDK.Workspace.Forms;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.Runtime.Semantics.SetCoercion;

namespace RDCore.Runtime.Semantics;

/// <summary>
/// Recursively evaluates a real, arbitrarily-nested expression tree at runtime — the runtime analogue
/// of <see cref="ExpressionStaticSemanticsEvaluator"/>. Where that walker determines a declared
/// <c>VBType</c>, this one produces the actual bound <see cref="VBTypedValue"/>, dispatching by the
/// node's own C# type (and, for operator nodes, by <c>Token</c>) to the matching runtime-semantics
/// rule, evaluating children first and short-circuiting the moment one is not a
/// <see cref="RuntimeSemanticsEvaluationResult.IsSuccess"/> — an error or an internal error alike, so a
/// gap deep in a tree never gets mistaken for a valid operand further up.
/// </summary>
/// <remarks>
/// Literal/<c>Me</c>/<c>New</c>/every operator are wired straight to their runtime semantics.
/// <c>SimpleName</c> reads a variable/constant's current bound value. <c>Index</c> resolves array-element
/// access (<c>Callee</c> evaluating to a <see cref="VBArrayValue"/>). <c>MemberAccess</c> reads a
/// <c>Field</c>/<c>Variable</c>-kind member off a live object instance. <c>TypeOfIs</c> checks the
/// operand's actual runtime class against the named class/interface, walking
/// <see cref="VBClassModuleSymbol.ImplementedInterfaces"/>.
/// <para>
/// Reading a value and invoking a procedure are different operations: a bare reference to a
/// <c>Function</c>/<c>Property Get</c>, a call through <c>MemberAccess</c> whose target isn't a plain
/// field, <c>DictionaryAccess</c> (<strong>MS-VBAL §5.6.14</strong>'s sugar for a call through the
/// owner's default member), and <c>AddressOf</c> (which must never be evaluated as a value read at all —
/// its whole point is to reference a procedure, not call it) all return
/// <see cref="RuntimeSemanticsEvaluationResult.InternalError"/> here rather than being misread as values.
/// A bare reference to a <c>Sub</c>, and an <c>Index</c> whose <c>Callee</c> is a bare name resolving to
/// one, invoke it instead, ByVal parameters only, same module,
/// no <c>Me</c>: see <c>InvokeSub</c>. <c>ProcedureInvoker</c> is <c>null</c>-checked at each of those two
/// call sites rather than required, so every existing caller that never passes one keeps working exactly
/// as before — those two sites just fall back to <c>InternalError</c> the same way they always did.
/// </para>
/// <para>
/// A jump statement's own label operand is never evaluated here: <see cref="LabelExpressions"/> reads it
/// directly, as <see cref="StatementStaticSemanticsEvaluator"/> does, and a label is not a symbol.
/// </para>
/// <para>
/// Every operator's runtime semantics comes from <see cref="IOperatorRuntimeSemanticsProvider"/> - one
/// instance per operator token, owned by the provider and reused for every evaluation, never rebuilt on
/// the fly.
/// </para>
/// </remarks>
public sealed partial class RuntimeExpressionEvaluator(IOperatorRuntimeSemanticsProvider OperatorProvider)
{
    /// <summary>
    /// The invoker a bare <c>Sub</c> call runs through. Settable rather than a
    /// constructor parameter, to break the circular dependency wiring one naturally creates:
    /// <c>RuntimeProcedureInvoker</c> itself needs a <c>ProcedureExecutor</c>, built from a
    /// <c>StatementRuntimeSemanticsProvider</c>, built from THIS evaluator — so the evaluator has to
    /// exist first, and this gets assigned once every other collaborator is composed. <c>null</c> until
    /// then, matching every existing caller that never needs procedure calls at all.
    /// </summary>
    public IProcedureInvoker? ProcedureInvoker { get; set; }

    /// <summary>
    /// Binds a member to whatever runs it - the workspace's own invoker, or the dispatcher that reaches
    /// outside it. Settable for the same construction-order reason as <see cref="ProcedureInvoker"/>.
    /// </summary>
    public ICallableBindingFactory? Bindings { get; set; }

    /// <summary>
    /// Let-coerces each argument of a bare <c>Sub</c> call to its own parameter's declared type
    /// (<strong>MS-VBAL §5.5.1.2</strong>) before passing it to <see cref="ProcedureInvoker"/> - ByVal
    /// parameter passing is itself a Let-target, the same as any other. Settable for the same
    /// construction-order reason as <see cref="ProcedureInvoker"/>.
    /// </summary>
    public ILetCoercionRuntimeSemanticsProvider? LetCoercionProvider { get; set; }

    /// <summary>
    /// Set-coerces an object argument to the declared class of its parameter (<strong>MS-VBAL §5.3.1.11</strong>:
    /// "the argument's data value is Set-assigned to the new local variable"), where a Let-coercion would take the value
    /// of the object's default member instead. Settable for the same construction-order reason as
    /// <see cref="LetCoercionProvider"/>; without one, an object argument is Let-coerced as before.
    /// </summary>
    public ISetCoercionRuntimeSemantics? SetCoercion { get; set; }

    /// <summary>
    /// Evaluates <paramref name="expression"/>, recursively evaluating its children first wherever a
    /// rule needs their bound values as operands.
    /// </summary>
    /// <param name="session">The runtime session the expression is evaluated against.</param>
    /// <param name="expression">The expression to evaluate — may be arbitrarily nested.</param>
    /// <param name="context">
    /// The scope a <c>SimpleName</c>, <c>Me</c>, <c>New</c>, or <c>MemberAccess</c>/<c>DictionaryAccess</c>
    /// with-relative expression resolves from.
    /// </param>
    /// <returns>
    /// The result of the first rule (own or a child's) that failed, or the final value when the whole
    /// tree evaluates successfully.
    /// </returns>
    public RuntimeSemanticsEvaluationResult Evaluate(IRuntimeSession session, ExpressionNode expression, RuntimeEvaluationContext context)
        => EvaluateBoundNode(session, BoundTreeOf(session, expression, context), context);

    // what a late-bound expression (BoundLate) evaluates to: its names and types resolved now, as MS-VBAL's run-time semantics resolve them. Its parts are
    // evaluated as expressions of their own, bound in their turn. Every other shape is always bound.
    private RuntimeSemanticsEvaluationResult EvaluateLate(IRuntimeSession session, ExpressionNode expression, RuntimeEvaluationContext context)
        => expression switch
        {
            SimpleNameExpressionNode simpleName => EvaluateSimpleName(session, context, simpleName),
            InstanceExpressionNode => EvaluateInstance(session, context, expression),
            NewExpressionNode newExpression => EvaluateNew(session, context, expression, newExpression),
            MemberAccessExpressionNode memberAccess => EvaluateMemberAccess(session, context, expression, memberAccess),
            IndexExpressionNode indexExpression => EvaluateIndex(session, context, expression, indexExpression),
            TypeOfIsExpressionNode typeOfIs => EvaluateTypeOfIs(session, context, expression, typeOfIs),
            _ => RuntimeSemanticsEvaluationResult.InternalError(),
        };

    // an element of what the Array keyword makes is a Variant holding a copy of what the argument came to - not a view of the variable it was read from,
    // which would be whatever that variable holds next. The array is a value the expression is, not a variable: an object in it is held by whatever the array
    // is assigned to, which is given a copy in cells of its own (ObjectReferences), and not by these.
    private static void SetArrayElement(VBResizableArrayValue array, int index, VBTypedValue element)
    {
        var value = DataValues.Copy(element is VBVariantValue variant ? variant : new VBVariantValue(element));
        array.TrySetElement(value is VBVariantValue copied ? ElementCells.OfVariant(copied) : BindingKnowledge.NewCell(value), index);
    }

    // MS-VBAL 3.3.5.2: the array operand is evaluated as the expression it is - for a variable, that is the array it holds (VBArrayType.CreateValue hands
    // back the stored instance, not a copy) - and only its bounds are read. An array that is not known has bounds that are not known, and is not known to be
    // no array: the error it would raise is the assumed value's, which is not stated. The same goes for a dimension that is not known.
    private static RuntimeSemanticsEvaluationResult ArrayBoundOf(
        IRuntimeSession session, ArrayBoundExpressionNode arrayBound, VBTypedValue array, VBTypedValue? dimension)
        => array.IsIndeterminate || dimension is { IsIndeterminate: true }
            ? RuntimeSemanticsEvaluationResult.Success(VBLongType.TypeInfo.CreateIndeterminateValue())
            : ArrayBoundRuntimeSemantics.Evaluate(arrayBound, array, dimension, session.Environment.Regional);

    private RuntimeSemanticsEvaluationResult EvaluateSimpleName(IRuntimeSession session, RuntimeEvaluationContext context, SimpleNameExpressionNode simpleName)
        => ReadSymbol(
            session, context, session.Symbols.Resolver.ResolveValue(simpleName, ScopeKind.Local, context.Scope).Symbol,
            nameOfEnclosingFunctionIsItsResult: true, call: simpleName);

    /// <summary>
    /// What a name that resolved to <paramref name="symbol"/> evaluates to when nothing supplies arguments to it: a
    /// call of a Sub, Function or Property Get with none, a constant's value, or a variable's.
    /// </summary>
    /// <remarks>
    /// Shared by a bare name and a name qualified by a project or module (<strong>MS-VBAL §5.6.12</strong>), which
    /// resolve differently and then mean the same thing. They differ in one rule only:
    /// <paramref name="nameOfEnclosingFunctionIsItsResult"/>. <paramref name="call"/> is the name as it is written, which a call is made at.
    /// </remarks>
    private RuntimeSemanticsEvaluationResult ReadSymbol(
        IRuntimeSession session, RuntimeEvaluationContext context, Symbol? symbol, bool nameOfEnclosingFunctionIsItsResult, SyntaxNode? call = null)
    {
        if (symbol is VBProcedureMemberSymbol sub)
        {
            // a bare reference to a Sub, with no enclosing Index to supply arguments, is a call with
            // none (MS-VBAL §5.6.10) - "Foo" alone, or Call Foo's own Callee.
            return InvokeProcedure(session, context, sub, [], call: call);
        }

        if (symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
        {
            var returningMember = (VBTypeMemberSymbol)symbol;
            // Deliberately NOT VBReturningMemberSymbol (its own base type): that also covers
            // Const/EnumConst/module-and-instance fields/UDT fields, every one of them a value to fold or
            // read below, not a call - a pre-existing bug this fix surfaced (never reachable before,
            // since nothing had read a module-level field by bare name).
            //
            // A bare reference to the ENCLOSING Function/Property Get's own name - context.Scope is
            // always that procedure's own Uri (RuntimeProcedureInvoker.Invoke's own RuntimeEvaluationContext
            // construction), so resolving the SAME name from that SAME scope and getting the SAME symbol
            // back proves self-reference - reads its function result variable (MS-VBAL §5.3.1) instead of
            // recursing; Foo(args), even with zero args via Call Foo(), goes through EvaluateIndex's own
            // TryResolveCallableSub before ever reaching here, which is the only way to actually recurse.
            // A bare reference to any OTHER Function/Property Get is also an implicit call (§5.6.10), with
            // none of its own arguments to supply. Only a BARE name is the function's result variable: `Module1.Foo`
            // names the function, from anywhere, and is a call.
            return nameOfEnclosingFunctionIsItsResult
                && returningMember.Uri.AbsoluteUri == context.Scope.AbsoluteUri && session.CallStack.Current is { } enclosing
                    ? Assumed(RuntimeSemanticsEvaluationResult.Success(enclosing.ReturnValue!))
                    : InvokeProcedure(session, context, returningMember, [], call: call);
        }

        // the base class's name, the object of a With, a Print or a graphics statement (ExpressionStaticSemanticsEvaluator.EvaluateReceiver): the instance.
        if (symbol is VBClassModuleSymbol && call is ExpressionNode name)
        {
            return EvaluateInstance(session, context, name);
        }

        // MS-VBAL 5.4.3.2 / 5.2.3.3: a Const statically evaluates to a value and is substituted at each
        // of its use sites, so the session allocates it no storage at all - reading one through
        // GetValue below threw "no runtime binding exists yet" for a module Const, and a local Const
        // never even reached the host. Its folded value stands in here instead.
        if (ConstantValueOf(symbol) is { } constantValue)
        {
            // a name in the value means what it means where the constant is declared, not where it is read.
            return FoldConstant(session, new RuntimeEvaluationContext(symbol!.ParentUri), symbol!, constantValue);
        }

        // a member of an enumeration that a library or the standard library stated has its value on the symbol, there being no declaration to fold
        // and no storage: MS-VBAL §5.2.3.4 gives an enumeration member the type Long, and a value of a library that does not fit in one wraps as VBA's does.
        if (symbol is VBEnumConstMemberSymbol && symbol.TryGetProperty(SymbolProperties.EnumValue, out var enumValue))
        {
            return Assumed(RuntimeSemanticsEvaluationResult.Success(new VBLongValue(unchecked((int)enumValue))));
        }

        if (symbol is VBEnumConstMemberSymbol { DeclaredValue: { } declaredValue } workspaceMember)
        {
            return EnumMemberValueOf(session, workspaceMember, declaredValue);
        }

        // a constant with no value to fold or state has no storage either, so there is nothing below for it to read:
        // a Const that carries no expression, and an Enum's own name evaluated as a value. Each is an interpreter gap,
        // not a program error, and GetValue would throw for want of a binding.
        if (symbol is { Kind: SymbolKindExt.Constant or SymbolKindExt.EnumMember or SymbolKindExt.Enum })
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // static semantics should already have rejected an unresolved, ambiguous, or duplicate name;
        // reaching here means that check was skipped.
        if (symbol is not ITypedSymbol typed)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return ReadVariable(session, typed, session.Symbols.Resolver.GetValue(symbol),
            session.CallStack.Current is { } frame && frame.TryGetReferencedType(symbol, out var referenced) ? referenced : null,
            symbol.GetProperty(SymbolProperties.AutoInstantiated));
    }

    /// <summary>
    /// The value of a variable, read through its binding: what a name that resolves to a variable evaluates to, whether it is resolved now or was bound
    /// already (<see cref="LanguageCore.Binding.BoundVariable"/>).
    /// </summary>
    /// <param name="session">The session the variable is read in.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="handle">Its binding, in the current activation.</param>
    /// <param name="referenced">The declared type of the variable a Variant reference parameter is bound to, if the variable is such a parameter.</param>
    /// <param name="isAutoInstantiated">Whether the variable is declared <c>As New</c>.</param>
    /// <param name="boundsOnly">
    /// Whether the variable is read for what an index expression indexes: a fixed-size array's bounds are its declaration's, and are certain whatever it was
    /// last assigned, so the read of one is not <see cref="AssumesVariables">assumed</see>; an element read out of it is (<see cref="IndexValue"/>).
    /// </param>
    private RuntimeSemanticsEvaluationResult ReadVariable(
        IRuntimeSession session, ITypedSymbol variable, IBindingHandle handle, VBType? referenced, bool isAutoInstantiated, bool boundsOnly = false)
    {
        // MS-VBAL §5.3.1.11: a Variant reference parameter bound to a variable of another type "is treated as having a declared type of Variant": what it reads is a
        // Variant, holding the variable's value as the type the variable is declared to be.
        if (referenced is not null)
        {
            return Assumed(RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(referenced.CreateValue(handle.ForReading()))));
        }

        var value = variable.ResolvedType.CreateValue(handle.ForReading());
        if (boundsOnly && AssumesVariables && value is VBFixedSizeArrayValue)
        {
            return RuntimeSemanticsEvaluationResult.Success(value.AsIndeterminate());
        }

        // MS-VBAL §5.2.3.1.4 / §2.5.1: a variable declared As New - a class module's default instance among them - is
        // never Nothing when it is referred to: the reference creates the object it was waiting for, which is also
        // why `Is Nothing` of it can never be true.
        return isAutoInstantiated && value is VBObjectValue { } held && held.IsNothing()
            && variable.ResolvedType is VBClassType { Symbol: { } classModule }
                ? Assumed(AutoInstantiate(session, handle, classModule, isDefaultInstance: variable is VBPredeclaredInstanceSymbol))
                : Assumed(RuntimeSemanticsEvaluationResult.Success(value));
    }

    /// <summary>
    /// Whether what a variable holds is assumed rather than read: a read of a variable gives the value its declared type allows, which is not known
    /// (<see cref="VBTypedValue.IsIndeterminate"/>), whatever the variable was last assigned.
    /// </summary>
    /// <remarks>
    /// 👉 An evaluation of code that does not follow its paths cannot say which assignment a read sees. A value that was assigned along one path is no
    /// fact about a read on another, so no read is trusted; what is written is still written, and the evaluation of the assignment is still observed.
    /// </remarks>
    public bool AssumesVariables { get; set; }

    /// <summary>
    /// The observation of the analysis the evaluator belongs to, if it belongs to one: told of every member the code accesses, and of every read that is
    /// <see cref="AssumesVariables">assumed</see>.
    /// </summary>
    public AnalysisObservation? Observation { get; set; }

    private RuntimeSemanticsEvaluationResult Assumed(RuntimeSemanticsEvaluationResult read)
    {
        if (!AssumesVariables || !read.IsSuccess || read.Result is not { } value)
        {
            return read;
        }

        Observation?.Assume();
        return RuntimeSemanticsEvaluationResult.Success(value.AsIndeterminate());
    }

    /// <summary>
    /// How many times the evaluation has assumed something, so far: what <see cref="ObserveMemberAccess"/> is given, taken before the member is accessed.
    /// </summary>
    internal long AssumedSoFar => Observation?.Assumptions ?? 0;

    /// <summary>
    /// States a member access that was just evaluated as a <see cref="MemberAccessFact"/>, if the evaluation is observed.
    /// </summary>
    /// <remarks>
    /// The object the member is accessed on carries what it is, and nothing of how it is declared, which is what makes an access late-bound: the declared type
    /// of the expression it is reached through is asked of the same rules that type it at compile time, as an interface member is.
    /// </remarks>
    /// <param name="session">The session the access was evaluated in.</param>
    /// <param name="context">The scope of the access; its <c>With</c> block, for an access that names no object.</param>
    /// <param name="access">The expression the access is evaluated for.</param>
    /// <param name="token">The operator of the access: <see cref="Tokens.MemberAccess"/> or <see cref="Tokens.DictionaryAccess"/>.</param>
    /// <param name="ownerExpression">The expression of the object, or <see langword="null"/> for the object of the enclosing <c>With</c> block.</param>
    /// <param name="owner">The object, as it was evaluated.</param>
    /// <param name="memberName">The name the code gives the member, or <see langword="null"/> when it gives none.</param>
    /// <param name="kind">What the access is, of what the code writes: <c>Explicit</c>, or <c>Implicit</c> with the member it implies.</param>
    /// <param name="assumedBefore">What <see cref="AssumedSoFar"/> was before the member was accessed.</param>
    /// <param name="result">What the access evaluated to: its error, if it is the code's, is the fact's.</param>
    internal void ObserveMemberAccess(
        IRuntimeSession session,
        RuntimeEvaluationContext context,
        ExpressionNode access,
        string token,
        ExpressionNode? ownerExpression,
        VBTypedValue? owner,
        string? memberName,
        MemberAccessOperationSemanticFlags kind,
        long assumedBefore,
        RuntimeSemanticsEvaluationResult result)
    {
        if (Observation is not { IsSuspended: false } observation)
        {
            return;
        }

        var flags = kind | (ownerExpression is null ? MemberAccessOperationSemanticFlags.WithBlockVariable : 0);
        var declared = DeclaredTypeOfOwner(session, context, ownerExpression ?? context.EnclosingWithTargetExpression);

        // what a class declares is read from the class as the session has it now, not as it was when the declaration was bound (CurrentTypes).
        if (declared is VBClassType declaredClass)
        {
            declared = CurrentTypes.Of(session.Symbols.Resolver, declaredClass);
        }

        VBTypeMemberSymbol? member = null;
        ImmutableArray<LateBoundCandidate>? candidates = null;
        if (declared is VBVariantType or VBObjectType)
        {
            flags |= MemberAccessOperationSemanticFlags.LateBound;
        }
        else if (declared is IVBMemberOwnerType { Members: var members })
        {
            // the default member is the one that is read or, where the class has none, the Property Let a Let of the object calls.
            var defaultMember = declared is VBClassType { Symbol: var declaredAs }
                ? ObjectDefaultMember.Of(declaredAs, RDCore.External.Automation.AutomationInvocation.Let)
                : null;
            member = memberName is not null
                ? PropertyBinding.Bind(
                    members.Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase)), PropertyUse.Read)
                : kind.HasFlag(MemberAccessOperationSemanticFlags.DefaultMember) ? defaultMember
                : kind.HasFlag(MemberAccessOperationSemanticFlags.NewEnumMember) && declared is VBClassType { Symbol: var classModule } ? EnumerationMemberOf(classModule)
                : null;
            if (member is not null && defaultMember is not null && defaultMember.SemanticId == member.SemanticId)
            {
                flags |= MemberAccessOperationSemanticFlags.DefaultMember;
            }

            // a member an extensible class does not declare is bound where the code runs, to a member of the object's class that has the name (MS-VBAL
            // §5.6.12), as an Object's is. The standard library's classes are the platform's, whose objects have the members their classes declare and no
            // other: none can answer the access, and it raises 438. A host's object can have members its library does not declare, which are not known.
            // A library's class is the interface the code is compiled against, which does not declare the member; a control's object is also its
            // extender's, whose members its class does not declare.
            if (member is null && memberName is not null && declared is VBClassType { Symbol: var declaredModule }
                && (VBProjectSymbol.ResolveClass(session.Symbols.Resolver, declaredModule) ?? declaredModule) is var extensible
                && extensible.GetProperty(SymbolProperties.Extensible))
            {
                var library = extensible.GetProperty(SymbolProperties.Library);
                flags |= MemberAccessOperationSemanticFlags.LateBound;
                candidates = library == SDK.Runtime.StdLib.StandardLibrary.LibraryName ? [] : null;
                if (library is not null && !IsControl(session, context, ownerExpression ?? context.EnclosingWithTargetExpression))
                {
                    flags |= MemberAccessOperationSemanticFlags.NotOnDeclaredInterface;
                }
            }
        }

        // the error is the access's when the object it is accessed on is known, and nothing it took to access the member was assumed.
        var isKnown = owner is { IsIndeterminate: false };
        var error = isKnown && observation.Assumptions == assumedBefore ? StatedErrors.Of(result.ErrorInfo) : null;

        // the default members an argument list or the name of a dictionary access given to the object goes through, of the class it is declared as
        // (MS-VBAL §5.6.13, §5.6.14). A dictionary access is the index of what the owner's default member returns, when that takes no parameters.
        const MemberAccessOperationSemanticFlags implied = MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember;
        var defaultMembers = memberName is null && (kind & implied) == implied
            && (kind & (MemberAccessOperationSemanticFlags.ArgumentList | MemberAccessOperationSemanticFlags.DictionaryAccess)) != 0
            ? DefaultMemberChain.Of(session.Symbols.Resolver, declared, kind.HasFlag(MemberAccessOperationSemanticFlags.DictionaryAccess)
                || access is DictionaryAccessExpressionNode
                || access is IndexExpressionNode { Arguments: var arguments } && !IndexExpressionNode.IsEmptyArgumentList(arguments))
            : null;

        observation.OnOperation(new MemberAccessFact(
            access.Identity,
            access.SourceLocation,
            token,
            (member as ITypedSymbol)?.ResolvedType,
            isKnown,
            error,
            memberName ?? member?.Name,
            flags)
        {
            LateBoundCandidates = candidates,
            DefaultMembers = defaultMembers,
        });
    }

    /// <summary>
    /// States the access of the enumeration member of the object a <c>For Each</c> goes through (<strong>MS-VBAL 5.4.2.4</strong>) as a
    /// <see cref="MemberAccessFact"/>, if the evaluation is observed: an array is enumerated without one, and so is not.
    /// </summary>
    /// <param name="session">The session the statement was evaluated in.</param>
    /// <param name="context">The scope of the statement.</param>
    /// <param name="collectionExpression">The expression of what is enumerated.</param>
    /// <param name="collection">What it evaluated to.</param>
    /// <param name="assumedBefore">What <see cref="AssumedSoFar"/> was before the enumeration began.</param>
    /// <param name="error">What the enumeration raised, if it did.</param>
    internal void ObserveEnumeration(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode collectionExpression, VBTypedValue collection, long assumedBefore, IVBRaisableError? error)
    {
        if (Observation is null || UnwrappedOwner(collection) is VBArrayValue)
        {
            return;
        }

        // an object that is not known is still declared as one: anything else that is not known may be an array.
        if (UnwrappedOwner(collection) is not VBObjectValue
            && !(collection.IsIndeterminate && DeclaredTypeOfOwner(session, context, collectionExpression) is VBClassType or VBObjectType))
        {
            return;
        }

        ObserveMemberAccess(session, context, collectionExpression, Tokens.MemberAccess, collectionExpression, collection, null,
            MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.NewEnumMember, assumedBefore,
            error is null ? RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void) : RuntimeSemanticsEvaluationResult.Error(error));
    }

    /// <summary>
    /// Whether <paramref name="expression"/> is classified as a variable: a name of a variable, a field of the module or a parameter; that name qualified
    /// by its module (<c>Module1.Kept</c>); a field of a record (<c>r.Item</c>); a public variable of an object whose class is declared (<c>obj.Child</c>);
    /// an element of an array (<c>items(1)</c>).
    /// </summary>
    /// <remarks>
    /// Anything else is taken to be a value - <c>New</c>, a call, a property, and a member of an object that is late bound, which MS-VBAL classifies as an
    /// unbound member. Classified by the declared types the static semantics give the expression, not by evaluating it: a call in it is made once, by
    /// whoever evaluates it.
    /// </remarks>
    internal bool DenotesAVariable(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression) => expression switch
    {
        SimpleNameExpressionNode name => IsAVariable(session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol),
        MemberAccessExpressionNode access when ResolveNamespaceQualified(session, context, access) is { } qualified => IsAVariable(qualified),

        // a member with no object before the dot is one of the With block variable (MS-VBAL §5.4.2.21): a field of a record is a variable, in a nested block
        // (`With .Inner`) too, which holds the field's record itself (observed in Excel). A member of an object is not classified here: it
        // is passed as a copy.
        MemberAccessExpressionNode { Owner: null } => IsRecord(context.EnclosingWithTarget),
        MemberAccessExpressionNode { Owner: { } owner } access => DeclaredTypeOfOwner(session, context, owner) switch
        {
            VBUserDefinedType => true,
            VBClassType declared => CurrentTypes.Of(session.Symbols.Resolver, declared).Members.FirstOrDefault(member
                => member.Name.Equals(access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase)) is { Kind: SymbolKindExt.Variable or SymbolKindExt.Field },
            _ => false,
        },
        IndexExpressionNode { Callee: var callee } => DeclaredTypeOfOwner(session, context, callee) is VBArrayType,
        _ => false,
    };

    internal static bool IsAVariable(Symbol? symbol) => symbol is { Kind: SymbolKindExt.Variable or SymbolKindExt.Field } or VBParameterSymbol;

    private static bool IsRecord(VBTypedValue? value) => value is VBUserDefinedTypeValue or VBVariantValue { TypedValue: VBUserDefinedTypeValue };

    private static bool IsAnObject(VBTypedValue? value) => value is VBObjectValue or VBVariantValue { TypedValue: VBObjectValue };

    // the declared type of an expression, as the static semantics read it - without evaluating it, which a caller that only needs to classify an
    // expression must not do a second time (a call in it would be made twice). It is typed where it is written (ScopeOf), in its With blocks
    // (StaticContextOf): a member with no object before the dot, and Me, are typed as any other expression.
    internal static VBType? DeclaredTypeOfOwner(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression)
        => ownerExpression is null ? null : DeclaredTypeIn(StaticContextOf(session, ScopeOf(session, context), context), ownerExpression, context);

    // the scope the session has for the procedure an expression is written in, an empty one where it has none: its names are found by the resolver all the same.
    private static LexicalScope ScopeOf(IRuntimeSession session, RuntimeEvaluationContext context)
        => session.Symbols.Scopes.TryGetScope(context.Scope, out var known) ? known : new LexicalScope(context.Scope, LexicalScopeKind.Procedure, null, []);

    // the type of the enclosing With block when its target is a record: the record's type, which is the declared type of the block's expression. The
    // static pass types a nested block's expression (.P) from the blocks around it; the record the block holds gives the same type without that walk.
    // Null for any other block, and outside one.
    internal static VBType? RecordBlockTypeOf(RuntimeEvaluationContext context)
        => context.EnclosingWithTarget is VBUserDefinedTypeValue { TypeInfo: var record } ? record : null;

    // whether an expression names a control of a form (Ok, Me.Ok, or .Ok in a With block of the form), as the static semantics read it where it is written:
    // the block's own expression is written in the blocks around it.
    private static bool IsControl(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression)
    {
        if (ownerExpression is null)
        {
            return false;
        }

        if (ReferenceEquals(ownerExpression, context.EnclosingWithTargetExpression))
        {
            var blocks = context.EnclosingWithExpressions;
            context = new RuntimeEvaluationContext(context.Scope, EnclosingWithExpressions: blocks.IsDefaultOrEmpty ? default : blocks.RemoveAt(blocks.Length - 1));
        }

        return ObjectValueStaticSemantics.DesignerControlOf(StaticContextOf(session, ScopeOf(session, context), context), ownerExpression) is not null;
    }

    // a variable declared As New is made by a New, which a form's class refuses where no host can make its form; a default instance is the form's own, made by
    // any reference, which a member of it that needs the form fails at.
    private static RuntimeSemanticsEvaluationResult AutoInstantiate(IRuntimeSession session, IBindingHandle handle, VBClassModuleSymbol classModule, bool isDefaultInstance)
    {
        // a declared type carries the class as it was when the type was built, and the class is what the instance is
        // made from: its members at the moment of the reference.
        // A class of a library is looked up by that library, as the name that declared it was qualified or resolved to it: only a name that is not qualified is
        // decided by the order the references are in, and the class here has already been decided.
        if (VBProjectSymbol.ResolveClass(session.Symbols.Resolver, classModule) is { } current)
        {
            classModule = current;
        }

        // the variable is left Nothing, and the next reference to it tries again.
        if ((NewExpressionRuntimeSemantics.CreationFailure(classModule, default)
            ?? (isDefaultInstance ? null : Execution.External.Forms.SessionForms.Of(session).CreationFailure(classModule, default))) is { } refused)
        {
            return refused;
        }

        var objectId = session.Objects.CreateObject();
        session.Symbols.CreateInstance(objectId, classModule);
        if (ExternalObjectCreation.Create(session, classModule, objectId, default) is { } notCreated)
        {
            return notCreated;
        }

        var created = new VBObjectValue(objectId);

        // the variable holds the object before Initialize runs, as it holds one a Set stored: the handler can already
        // reach it through the variable, and the reference must not be lost if it does.
        var before = ObjectReferences.HeldIn(session, handle);
        handle.SetValue(session.Symbols.Resolver, created.RuntimeValue);
        ObjectReferences.Rebind(session, handle, before);

        if (InitializeNew(session, classModule, objectId) is { } failed)
        {
            // the variable is left Nothing, and the next reference to it makes another object (MS-VBA, observed in Excel) - unless Initialize gave it another.
            // An error that ends the program lets go of nothing (RuntimeProcedureInvoker.AnErrorEndsTheProgram).
            if (failed.IsError && !RuntimeProcedureInvoker.NothingHandlesAnError(session)
                && ObjectReferences.HeldIn(session, handle) is var held && held.Contains(objectId))
            {
                if (FormObject.IsFormClass(classModule))
                {
                    Execution.External.Forms.SessionForms.Of(session).Discard(session, objectId, terminates: false);
                }

                handle.SetValue(session.Symbols.Resolver, VBObjectValue.Nothing.RuntimeValue);
                ObjectReferences.Rebind(session, handle, held);
            }

            return failed;
        }

        return RuntimeSemanticsEvaluationResult.Success(created);
    }

    // runs the Initialize of an object just made: the error it left unhandled, or null. An object whose Class_Initialize failed runs no Class_Terminate when it
    // is let go of (MS-VBA, observed in Excel for a class); a form is let go of by what made it (SessionForms.Discard).
    private static RuntimeSemanticsEvaluationResult? InitializeNew(IRuntimeSession session, VBClassModuleSymbol classModule, VBRuntimeObjectId objectId)
    {
        if (session.Lifecycle?.Initialize(objectId) is not { IsSuccess: false } failed)
        {
            return null;
        }

        if (failed.IsError && !FormObject.IsFormClass(classModule))
        {
            session.Objects.TryBeginTerminate(objectId);
        }

        return failed;
    }

    // the project or procedural module an expression names, when it names one (MS-VBAL §5.6.12) - decided by the
    // classification the compiler uses, so that what is compiled as a namespace is run as one.
    private static Symbol? TryClassifyNamespace(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
        => session.Symbols.Resolver.NamespaceOf(expression, context.Scope);

    // the enumeration an expression names - `Mode`, or `Widgets.Mode` - when it names one: classified by what the name resolves to, as a namespace is.
    private static VBEnumType? TryClassifyEnumeration(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
    {
        var named = expression switch
        {
            SimpleNameExpressionNode name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when TryClassifyNamespace(session, context, owner) is { } qualifier
                => ResolveNamespaceMember(session, context, qualifier, access),
            _ => null,
        };

        return named is VBEnumMemberSymbol { ResolvedType: VBEnumType enumeration } ? enumeration : null;
    }

    /// <summary>
    /// What a member access names when its owner is a project or a procedural module (<strong>MS-VBAL §5.6.12</strong>) - <c>Module1.Count</c>, a
    /// variable of the module - rather than a member of a value: the symbol the name means unqualified there, for an assignment to write to as it
    /// writes to that bare name.
    /// </summary>
    /// <remarks>
    /// A member access bound as a member of a value (<see cref="BoundMember"/>: its owner is a variable, or an object of a class) is none, which the
    /// binding decided once: its owner is not classified again.
    /// </remarks>
    /// <returns>The member, or <see langword="null"/> when the owner is no namespace, or names no such member.</returns>
    internal Symbol? ResolveNamespaceQualified(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess)
        => memberAccess.Owner is { } owner && BoundTreeOf(session, memberAccess, context) is not BoundMember
            && TryClassifyNamespace(session, context, owner) is { } qualifier
            ? ResolveNamespaceMember(session, context, qualifier, memberAccess)
            : null;

    // the member of a namespace a qualified name refers to, or null when there is none to refer to - which static
    // semantics should have rejected, as it should an unresolved bare name.
    private static Symbol? ResolveNamespaceMember(
        IRuntimeSession session, RuntimeEvaluationContext context, Symbol qualifier, MemberAccessExpressionNode access)
        => session.Symbols.Resolver.ResolveMember(qualifier, access.Member, context.Scope).Symbol is { } member
            && !NamespaceExpressions.IsNamespace(member) ? member : null;

    // null for anything that is not a Const, and for a Const whose declaration carried no expression. No
    // constant has a binding to read instead: a member of a library's enumeration has its value on the
    // symbol (ReadSymbol), and one that has neither is an internal error.
    private static ExpressionNode? ConstantValueOf(Symbol? symbol) => symbol switch
    {
        VBConstantMemberSymbol { Value: { } value } => value,
        VBLocalConstantSymbol { Value: { } value } => value,
        _ => null,
    };

    // each constant's value, with the expression it was folded from: a module loaded again while the program waits declares the constant anew, by the same
    // identity, and an edit may have given it another value, which is folded once in its turn.
    private readonly Dictionary<SemanticId, (ExpressionNode Expression, VBTypedValue Value)> _foldedConstants = [];
    private readonly HashSet<SemanticId> _foldingConstants = [];

    /// <summary>
    /// Reduces <paramref name="constantExpression"/>, the constant expression declared by
    /// <paramref name="owner"/>, to its value, once each time its module is loaded.
    /// </summary>
    /// <param name="session">The session the expression resolves its own names against.</param>
    /// <param name="owner">The symbol that declares it: a <c>Const</c>, or a parameter with a default.</param>
    /// <param name="constantExpression">The expression to reduce.</param>
    /// <returns>Its value, or <c>null</c> when it could not be reduced.</returns>
    /// <remarks>
    /// For a caller that holds a declared constant expression but has no evaluation of its own to fold
    /// it into, as for an omitted <c>Optional</c> argument on a default-member call. It shares this evaluator's memo, so a
    /// constant expression is reduced once however many callers ask for it.
    /// </remarks>
    public VBTypedValue? Fold(IRuntimeSession session, Symbol owner, ExpressionNode constantExpression)
    {
        var result = FoldConstant(session, new RuntimeEvaluationContext(owner.ParentUri), owner, constantExpression);
        return result.IsSuccess ? result.Result : null;
    }

    /// <summary>
    /// The value an optional parameter takes when the call supplies no argument for it.
    /// </summary>
    /// <remarks>
    /// <strong>MS-VBAL §5.3.1.11</strong>: "If the parameter has a specified default value other than <c>Nothing</c>, this default value is
    /// <c>Let</c>-assigned to the new local variable. If the parameter has a specified default value of <c>Nothing</c>, this default value is
    /// <c>Set</c>-assigned to the new local variable. If the parameter has no specified default value, the new local variables is initialized
    /// to the default value for its declared type" - a <c>Variant</c>'s being Missing (<see cref="RuntimeProcedureInvoker.OmittedArgumentValue"/>).
    /// <para>
    /// The default is a constant expression (<strong>MS-VBAL §5.3.1.5</strong>), reduced by the same fold a <c>Const</c>'s is and therefore
    /// once however many times the procedure is called without it; then <c>Let</c>-coerced to the parameter's declared type, as an argument
    /// would be: <c>Optional w As Variant = 5</c> holds an <c>Integer</c> in a <c>Variant</c>, <c>Optional b As Byte = 300</c> overflows. A
    /// default of <c>Nothing</c> is not coerced, which would ask <c>Nothing</c> for its default member and fail with error 91: an object or a
    /// class parameter takes it as it is, and a <c>Variant</c> holds it. A parameter of any other type cannot be <c>Set</c>-assigned at all,
    /// and gets the coercion's error.
    /// </para>
    /// <para>
    /// A standard-library <c>Compare</c> parameter that takes the calling module's <c>Option Compare</c> when omitted
    /// (<see cref="SymbolProperties.DefaultsToOptionCompare"/>) takes that instead of its declared default.
    /// </para>
    /// <para>
    /// A call's argument binding, the call a Let-coercion makes to an object's default member, <c>CallByName</c>, and the declared defaults a
    /// variable starts as (<see cref="DeclaredVariableDefaults"/>) all ask here, so that they agree.
    /// </para>
    /// </remarks>
    /// <param name="session">The session the default's names resolve against.</param>
    /// <param name="parameter">The optional parameter the call left out.</param>
    /// <returns>The value, or the error reducing or coercing the default raised.</returns>
    public RuntimeSemanticsEvaluationResult OmittedArgument(IRuntimeSession session, VBParameterSymbol parameter)
    {
        // what a declared default is let-coerced to does not change from one call to the next: it is made once for each parameter, and
        // a value is immutable - the parameter is a cell made of it. Not under an analysis, whose observer is told of the coercion each time; not for a
        // Compare parameter, whose value is the calling module's.
        if (Observation is not null || AssumesVariables || parameter.TryGetProperty(SymbolProperties.DefaultsToOptionCompare, out var callers) && callers)
        {
            return EvaluateOmittedArgument(session, parameter);
        }

        if (_omittedArguments.TryGetValue(parameter, out var known))
        {
            return known;
        }

        // an array is not kept: the procedure that is given one can change it, so each call is given its own.
        var omitted = EvaluateOmittedArgument(session, parameter);
        if (omitted.IsSuccess && omitted.Result is not VBArrayValue)
        {
            _omittedArguments[parameter] = omitted;
        }

        return omitted;
    }

    private readonly ConcurrentDictionary<VBParameterSymbol, RuntimeSemanticsEvaluationResult> _omittedArguments = new(ReferenceEqualityComparer.Instance);

    private RuntimeSemanticsEvaluationResult EvaluateOmittedArgument(IRuntimeSession session, VBParameterSymbol parameter)
    {
        // MS-VBAL 6.1.2.11: a comparing member's omitted Compare "uses the <option-compare-directive> of the calling module". A call
        // binds its arguments before the callee's frame is pushed, and an external call pushes none, so the current frame is still the
        // caller's; and CurrentCompareMode has already resolved Option Compare Database the way the comparison operators do. The value is
        // a VbCompareMethod constant, which needs no coercion. The declared default is what a caller with no calling module gets.
        if (parameter.TryGetProperty(SymbolProperties.DefaultsToOptionCompare, out var optionCompare) && optionCompare)
        {
            return RuntimeSemanticsEvaluationResult.Success(new VBLongValue(
                (int)(session.CurrentCompareMode() is OptionCompare.Text ? VBCompareMethod.VBTextCompare : VBCompareMethod.VBBinaryCompare)));
        }

        if (parameter.DefaultValue is not { } declaredDefault)
        {
            return RuntimeSemanticsEvaluationResult.Success(RuntimeProcedureInvoker.OmittedArgumentValue(parameter));
        }

        if (LetCoercionProvider is null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var foldResult = FoldConstant(session, new RuntimeEvaluationContext(parameter.ParentUri), parameter, declaredDefault);
        if (!foldResult.IsSuccess)
        {
            return foldResult;
        }

        var folded = foldResult.Result!;
        if ((folded is VBVariantValue { TypedValue: var held } ? held : folded) is VBObjectValue nothing && nothing.IsNothing())
        {
            switch (parameter.ResolvedType)
            {
                case VBObjectType or VBClassType:
                    return RuntimeSemanticsEvaluationResult.Success(nothing);
                case VBVariantType:
                    return RuntimeSemanticsEvaluationResult.Success(new VBVariantValue(nothing));
            }
        }

        // the conversion is located at the default itself, the expression it converts, which is in the callee's declaration.
        var defaultFrame = new LetCoercionStackFrame(declaredDefault.Identity, InputIndex.CoercionSourceValue,
            folded, new VBTypeDescValue(parameter.ResolvedType), ConversionSite.Argument);
        var defaultCoercion = LetCoercionProvider.EvaluateLetCoercionSemantics(session.Symbols.Resolver, declaredDefault, defaultFrame);
        if (!defaultCoercion.IsApplicable)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return defaultCoercion.IsSuccess
            ? RuntimeSemanticsEvaluationResult.Success(defaultCoercion.Result!)
            : RuntimeSemanticsEvaluationResult.Error(defaultCoercion.ErrorInfo!);
    }

    /// <summary>
    /// Reduces every <c>Const</c> in <paramref name="constants"/> to its value, once, ahead of the run.
    /// </summary>
    /// <remarks>
    /// A constant expression is constant: reducing it again at each of its use sites would give the
    /// same answer for more work every time. This is the fold, and <c>EvaluateSimpleName</c> reads its
    /// result. A constant this is never called for is still folded — once — the first time a use site
    /// asks for it, which is what reaches a constant declared by a module other than the one being run.
    /// </remarks>
    /// <param name="session">The session the constant expressions resolve their own names against.</param>
    /// <param name="constants">The constant symbols to fold. Anything else is ignored.</param>
    /// <returns>
    /// What folding a constant raised, as the compile error MS-VBA reports for it (Excel-verified): a value that does not fit is
    /// <see cref="VBCompileErrorId.Overflow"/>, a division by zero <see cref="VBCompileErrorId.DivisionByZero"/>, a value of the wrong type
    /// <see cref="VBCompileErrorId.TypeMismatch"/>. A value that is no constant expression is not folded: the declaration pass reports it.
    /// </returns>
    public ImmutableArray<VBCompileErrorInfo> FoldConstants(IRuntimeSession session, IEnumerable<Symbol> constants)
    {
        var errors = ImmutableArray.CreateBuilder<VBCompileErrorInfo>();
        foreach (var constant in constants)
        {
            // an Enum member is folded only when its value is a constant expression: what calls a function is not run here.
            var value = constant is VBEnumConstMemberSymbol { DeclaredValue.BaseValue: { } written }
                ? ConstantExpressionStaticSemantics.IsConstantExpression(session.Symbols.Resolver, constant.ParentUri, written) ? written : null
                : ConstantValueOf(constant);
            if (value is null || ReadsWhatRuns(session, constant, value))
            {
                continue;
            }

            // the declaring scope, not the run's: a constant's expression is written where the
            // constant is, and a name in it binds from there.
            var folded = FoldConstant(session, new RuntimeEvaluationContext(constant.ParentUri), constant, value);
            if (!folded.IsSuccess && folded.ErrorInfo?.ErrorId switch
                {
                    (int)VBRuntimeErrorId.Overflow => VBCompileErrorId.Overflow,
                    (int)VBRuntimeErrorId.DivisionByZero => VBCompileErrorId.DivisionByZero,
                    (int)VBRuntimeErrorId.TypeMismatch => VBCompileErrorId.TypeMismatch,
                    _ => (VBCompileErrorId?)null,
                } is { } compileError)
            {
                errors.Add(VBCompileErrorInfo.For(compileError, value.SourceLocation, constant.Name));
            }
        }

        return errors.ToImmutable();
    }

    /// <summary>
    /// The value of a constant expression (<strong>MS-VBAL §5.6.16.1</strong>) that is not part of the code of <paramref name="module"/>, evaluated as if it
    /// were written in the module's declarations section: its names are bound there, under the module's directives.
    /// </summary>
    /// <param name="session">The session the expression is evaluated in.</param>
    /// <param name="module">The module.</param>
    /// <param name="expression">The expression.</param>
    /// <param name="type">The type its value is Let-coerced to; its own when <see langword="null"/>.</param>
    /// <returns>Its value, or the error evaluating or coercing it raises; <see langword="null"/> when it is not a constant expression.</returns>
    internal RuntimeSemanticsEvaluationResult? EvaluateConstant(IRuntimeSession session, VBModuleSymbol module, ExpressionNode expression, VBType? type)
    {
        if (!ConstantExpressionStaticSemantics.IsConstantExpression(session.Symbols.Resolver, module.Uri, expression))
        {
            return null;
        }

        using var directives = RuntimeCallStack.Under(session.CallStack, module.Directives);
        var result = Evaluate(session, expression, new RuntimeEvaluationContext(module.Uri));
        return result.IsSuccess && type is not null ? CoerceGiven(session, result.Result!, type, expression.SourceLocation) : result;
    }

    // whether the value of a Const reads what has no value until the code runs - a variable, a function - which is no constant expression (MS-VBAL
    // §5.6.16.1) and cannot be folded. A parameter's default is another declaration's, and Nothing is a value that folds.
    private static bool ReadsWhatRuns(IRuntimeSession session, Symbol constant, ExpressionNode value)
        => constant is VBConstantMemberSymbol or VBLocalConstantSymbol
            && ConstantExpressionStaticSemantics.ValueErrorOf(session.Symbols.Resolver, constant, value) is { VBCompileErrorId: VBCompileErrorId.ConstantExpressionRequired };

    // MS-VBAL 5.2.3.2: "the constant binding of a constant ... is the data value of the <constant-expression> Let-coerced to the declared
    // type of the constant" - which, without an As clause or a type character, is the expression's own, so there is nothing to coerce to.
    // MS-VBAL 5.2.3.4: an Enum member's expression is "coerced to value type Long", and an Enum named in an As clause means Long. A
    // parameter's default is coerced by its call instead.
    private static VBType? DeclaredTypeOfConstant(Symbol constant) => constant switch
    {
        VBEnumConstMemberSymbol => VBLongType.TypeInfo,
        VBConstantMemberSymbol { ResolvedType: not VBUnknownType and var declared } => VBEnumType.AsDeclaredType(declared),
        VBLocalConstantSymbol { ResolvedType: not (null or VBUnknownType) and var declared } => VBEnumType.AsDeclaredType(declared),
        _ => null,
    };

    private RuntimeSemanticsEvaluationResult CoerceConstant(IRuntimeSession session, ExpressionNode value, VBTypedValue folded, VBType declaredType)
    {
        if (LetCoercionProvider is null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var frame = new LetCoercionStackFrame(value.Identity, InputIndex.CoercionSourceValue,
            folded, new VBTypeDescValue(declaredType), ConversionSite.ConstantDeclaration);
        var coercion = LetCoercionProvider.EvaluateLetCoercionSemantics(session.Symbols.Resolver, value, frame);
        if (!coercion.IsApplicable)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return coercion.IsSuccess
            ? RuntimeSemanticsEvaluationResult.Success(coercion.Result!)
            : RuntimeSemanticsEvaluationResult.Error(coercion.ErrorInfo!);
    }

    // MS-VBAL 5.2.3.4: a member of a workspace Enum is the nearest expression at or before it, as a Long, plus how far past that member it
    // is - or that distance alone, the first member being 0. The expression is written in the Enum's module, and its names bind from there.
    private RuntimeSemanticsEvaluationResult EnumMemberValueOf(IRuntimeSession session, VBEnumConstMemberSymbol member, EnumMemberValue declared)
    {
        long value = declared.Offset;
        if (declared.BaseValue is { } expression)
        {
            var folded = FoldConstant(session, new RuntimeEvaluationContext(member.ParentUri), member, expression);
            if (!folded.IsSuccess)
            {
                return folded;
            }

            value += ((VBLongValue)folded.Result!).Value;
        }

        return value <= int.MaxValue
            ? Assumed(RuntimeSemanticsEvaluationResult.Success(new VBLongValue((int)value)))
            : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.Overflow, declared.BaseValue?.SourceLocation ?? default,
                Exceptions.VBRuntimeError_ArithmeticOverflow));
    }

    private RuntimeSemanticsEvaluationResult FoldConstant(IRuntimeSession session, RuntimeEvaluationContext context, Symbol constant, ExpressionNode value)
    {
        var id = constant.SemanticId;
        if (_foldedConstants.TryGetValue(id, out var folded) && ReferenceEquals(folded.Expression, value))
        {
            return RuntimeSemanticsEvaluationResult.Success(folded.Value);
        }

        // a constant expression may name another constant, so folding one can fold others; a cycle
        // between them is a compile error of the module (ConstantExpressionStaticSemantics), which does not
        // load: only another module, read while that one did not load, can still ask for one, and the guard
        // keeps that from recursing until the stack runs out.
        if (!_foldingConstants.Add(id))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // a value that is no constant expression reads what has no value until the code runs, and is the compile error of its module (the declaration
        // pass's): only another module, read while that one did not load, asks for it.
        if (ReadsWhatRuns(session, constant, value))
        {
            _foldingConstants.Remove(id);
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        try
        {
            // the strings it compares are compared as the declaring module says (MS-VBAL §5.2.1.1): the value is kept, so it cannot depend on its first reader.
            using var declaring = RuntimeCallStack.Under(session.CallStack, RuntimeProcedureInvoker.DeclaringModuleDirectives(session.Symbols, constant));
            var result = Evaluate(session, value, context);
            if (result.IsSuccess && DeclaredTypeOfConstant(constant) is { } declaredType)
            {
                result = CoerceConstant(session, value, result.Result!, declaredType);
            }

            if (result.IsSuccess)
            {
                _foldedConstants[id] = (value, result.Result!);
            }
            return result;
        }
        finally
        {
            _foldingConstants.Remove(id);
        }
    }

    // MS-VBAL §5.6.16.2: a conditional-compilation constant that names nothing is the value 0 - not a
    // compile error, and Option Explicit (a variable-declaration concern) has no bearing on it.
    // A constant the module declares itself shadows the project's of the same name (§3.4.1).
    private static RuntimeSemanticsEvaluationResult EvaluatePrecompilerConstant(IRuntimeSession session, RuntimeEvaluationContext context, PrecompilerNameExpressionNode name)
    {
        if (context.ConditionalConstant?.Invoke(name.Name) is { } moduleConstant)
        {
            return RuntimeSemanticsEvaluationResult.Success(moduleConstant);
        }

        return RuntimeSemanticsEvaluationResult.Success(ProjectConditionalConstants.ValueOf(session, context.Scope, name.Name) ?? new VBIntegerValue(0));
    }

    // what Me is in the code that runs, for an expression that is Me or one that a member of the instance is reached through.
    internal static RuntimeSemanticsEvaluationResult EvaluateInstance(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
    {
        // "Me" is a reserved word - the parser never produces a SimpleNameExpressionNode for it - but
        // the symbol it resolves to (the implicit parameter 0 of a class module member) really is named
        // "Me", so the same name-resolution machinery a SimpleName read uses finds it here too.
        var result = session.Symbols.Resolver.ResolveValue(Tokens.Me, ScopeKind.Local, context.Scope);
        return result.Symbol is { } meSymbol
            ? InstanceExpressionRuntimeSemantics.Instance.Evaluate(session, new(), expression, new VBSymbolDescValue(meSymbol))
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    private static RuntimeSemanticsEvaluationResult EvaluateNew(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, NewExpressionNode newExpression)
    {
        if (TryGetQualifiedTypeName(newExpression.TypeExpression) is not var (qualifier, typeName) || typeName is null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var result = VBProjectSymbol.ResolveQualifiedType(
            session.Symbols.Resolver, qualifier, typeName, context.Scope,
            ProjectVisibility.Instance, ProjectVisibility.ProjectOf(session.Symbols, context.Scope));
        return result.Symbol is VBClassModuleSymbol classModule
            ? CreateObject(session, expression, classModule)
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // an object of a class, created for a New expression: held by the statement, and initialized. Compiled code makes the object of a New it evaluates here
    // too (CompiledActivation.New).
    internal static RuntimeSemanticsEvaluationResult CreateObject(IRuntimeSession session, ExpressionNode expression, VBClassModuleSymbol classModule)
        => CreateObject(session, classModule, expression.SourceLocation);

    // an object of a class made for a value from outside the program (JsonValues), as New makes one: held until the invocation it is given to lets go of
    // its temporaries, and initialized.
    internal static RuntimeSemanticsEvaluationResult CreateObject(IRuntimeSession session, VBClassModuleSymbol classModule)
        => CreateObject(session, classModule, default);

    private static RuntimeSemanticsEvaluationResult CreateObject(IRuntimeSession session, VBClassModuleSymbol classModule, SourceLocation site)
        => NewObject(session, classModule, site, out var reference) ?? RuntimeSemanticsEvaluationResult.Success(Compiled.ObjectOperations.ValueOf(reference));

    // the object the default instance of a predeclared class holds, for a member a host invokes on it (ProgramMachine), as a reference to the class's name
    // reads it: made by this reference when it holds none, and initialized then (MS-VBAL §5.2.4.1.2, §2.5.1). The variable keeps it, and the invocation
    // does not hold it.
    internal static RuntimeSemanticsEvaluationResult DefaultInstanceOf(IRuntimeSession session, VBClassModuleSymbol classModule)
    {
        var resolver = session.Symbols.Resolver;
        var instance = new VBPredeclaredInstanceSymbol(classModule);
        if (!resolver.TryGetAddress(instance, out var address) || !resolver.TryRead(address, out var handle))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return instance.ResolvedType.CreateValue(handle.ForReading()) is VBObjectValue held && !held.IsNothing()
            ? RuntimeSemanticsEvaluationResult.Success(held)
            : AutoInstantiate(session, handle, classModule, isDefaultInstance: true);
    }

    // an object of classModule made as a New expression makes one (MS-VBAL §5.6.8), an error making it reported at site: the reference to it is the value of
    // the expression, which the statement holds until it is over, and its Initialize runs on the live object before the reference is given to anything
    // (MS-VBAL §5.3.1.10). The result is the error making it raised, or the one its Initialize left unhandled; none when it is made, and reference is the
    // object's.
    internal static RuntimeSemanticsEvaluationResult? NewObject(
        IRuntimeSession session, VBClassModuleSymbol classModule, SourceLocation site, out IRuntimeValue reference)
    {
        if (NewExpressionRuntimeSemantics.TryCreate(session, classModule, site, out var objectId) is { } failed)
        {
            reference = VBObjectValue.Nothing.RuntimeValue;
            return failed;
        }

        // whatever the object is assigned to holds it by the end of the statement, and one nothing kept (`Use New Widget`, a New passed as an argument the
        // callee does not keep) is destroyed then.
        reference = new VBRuntimeValue<VBRuntimeObjectId>(objectId);
        ObjectReferences.HoldTemporarily(session, reference);
        var failure = InitializeNew(session, classModule, objectId);
        if (failure is not null && FormObject.IsFormClass(classModule))
        {
            Execution.External.Forms.SessionForms.Of(session).Discard(session, objectId, terminates: true);
        }

        return failure;
    }

    private RuntimeSemanticsEvaluationResult EvaluateMemberAccess(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, MemberAccessExpressionNode memberAccess)
    {
        // MS-VBAL §5.6.12: a member of a project or a procedural module is not a member of a value - there is
        // no object to evaluate. `Constants.vbCrLf`, `Information.Erl`, `VBA.Strings.LenB`: the name is resolved
        // in the namespace and means what it would unqualified.
        if (memberAccess.Owner is { } namespaceExpression
            && TryClassifyNamespace(session, context, namespaceExpression) is { } qualifier)
        {
            return ReadSymbol(
                session, context, ResolveNamespaceMember(session, context, qualifier, memberAccess), nameOfEnclosingFunctionIsItsResult: false, call: memberAccess);
        }

        // MS-VBAL §5.6.12: likewise a member of an enumeration named by its type is a constant to read, not a member of a value.
        if (memberAccess.Owner is { } enumerationExpression && TryClassifyEnumeration(session, context, enumerationExpression) is { } enumeration)
        {
            return ReadSymbol(
                session, context, enumeration.Members.FirstOrDefault(member => string.Equals(member.Name, memberAccess.Member.IdentifierName, StringComparison.OrdinalIgnoreCase)),
                nameOfEnclosingFunctionIsItsResult: false);
        }

        var ownerResult = EvaluateOwner(session, context, memberAccess);
        if (!ownerResult.IsSuccess)
        {
            return ownerResult;
        }

        var owner = ownerResult.Result!;
        var memberName = memberAccess.Member.IdentifierName;
        var assumedBefore = AssumedSoFar;
        var result = AccessMember(session, context, memberAccess, owner, memberName);
        ObserveMemberAccess(session, context, expression, Tokens.MemberAccess, memberAccess.Owner, owner, memberName,
            MemberAccessOperationSemanticFlags.Explicit, assumedBefore, result);
        return result;
    }

    // isRecursive: the arguments went to the default member of an object a default member returned (MS-VBAL §5.6.13), and not to the first one.
    private RuntimeSemanticsEvaluationResult CallDefaultMember(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, IndexExpressionNode indexExpression, VBObjectValue indexed,
        out bool isRecursive)
    {
        isRecursive = false;
        if (indexed.IsNothing())
        {
            return ArgumentsBeforeReceiverError(session, context, indexExpression.Arguments, RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, expression.SourceLocation, Exceptions.VBMemberAccess_ObjectVariableNotSet_Verbose)));
        }

        if (TryResolveDefaultMember(session, context, indexExpression.Callee, indexed) is not { } defaultMember)
        {
            // a default property that has only a Property Let is there, and cannot be read: 450, and 438 for a class that has none (MS-VBA, observed in Excel).
            var isOnlyAssigned = session.Symbols.TryGetInstance(indexed.Value, out var assigned)
                && !Execution.External.Automation.LateBinding.IsLateBound(assigned.ClassModule)
                && ObjectDefaultMember.Of(assigned.ClassModule, RDCore.External.Automation.AutomationInvocation.Let) is not null;
            return ArgumentsBeforeReceiverError(session, context, indexExpression.Arguments, RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                isOnlyAssigned
                    ? VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment
                    : VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod,
                expression.SourceLocation, "The object has no default member that can be read with arguments.")));
        }

        // MS-VBAL §5.4.2.1: a call statement calls no property, the default member of an object included: bound late it is error 450, and the Property Get
        // is not called (recorded in Excel). A statement's own call expression is the one StatementCall made for it.
        if (defaultMember.Member is VBPropertyGetMemberSymbol
            && _statementCalls.TryGetValue(indexExpression.Callee, out var statement) && ReferenceEquals(statement, indexExpression)
            && session.Symbols.TryGetInstance(indexed.Value, out var instance)
            && !Execution.External.Automation.LateBinding.IsLateBound(instance.ClassModule)
            && !SymbolProperties.IsOfALibraryProject(instance.ClassModule))
        {
            return ArgumentsBeforeReceiverError(session, context, indexExpression.Arguments, RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, expression.SourceLocation,
                $"'{defaultMember.Member.Name}' is a property, which a call statement does not call.")));
        }

        // MS-VBAL §5.6.13: a default member that takes no parameters is called with none, and the arguments apply to what it returns, as if it were the
        // index expression's callee: the default member of the object it returns, again, or an element of the array (recorded in Excel). Called late, on
        // an Object or a Variant, only an object takes them: IDispatch is asked for the default member given the arguments, which a value that is not an
        // object cannot take (451, recorded in Excel).
        if (ReturnsToBeIndexed(defaultMember.Member, indexExpression.Arguments))
        {
            var returned = InvokeProcedure(session, context, defaultMember.Member, [], defaultMember.Receiver, call: indexExpression);
            var held = returned.Result;
            while (held is VBVariantValue { TypedValue: { } wrapped })
            {
                held = wrapped;
            }

            if (returned.IsSuccess && held is not VBObjectValue && DeclaredTypeOfOwner(session, context, indexExpression.Callee) is VBObjectType or VBVariantType)
            {
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject,
                    expression.SourceLocation, "The default member takes no arguments, and what it returned is not an object to give them to."));
            }

            isRecursive = returned.IsSuccess && held is VBObjectValue;
            return IndexValue(session, context, expression, indexExpression, returned);
        }

        return InvokeProcedure(session, context, defaultMember.Member, indexExpression.Arguments, defaultMember.Receiver, reachedThrough: indexExpression.Callee,
            call: indexExpression);
    }

    // MS-VBA evaluates the arguments of a call of a member before it raises the error the receiver has - 91 for no object, 438 for no such member - and an
    // argument that raises one wins (observed in Excel): the arguments are evaluated for what they do, and the receiver's error is what is left.
    private RuntimeSemanticsEvaluationResult ArgumentsBeforeReceiverError(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<ExpressionNode> arguments, RuntimeSemanticsEvaluationResult receiverError)
    {
        foreach (var argument in arguments)
        {
            if (WrittenValueOf(argument) is not (MissingArgumentNode or AddressOfExpressionNode) and var value
                && Evaluate(session, value, context) is { IsSuccess: false } failed)
            {
                return failed;
            }
        }

        return receiverError;
    }

    // a member of an object called with the arguments of the index (IsCall), or read to be indexed by them: a function that declares no parameters returns what is indexed.
    private (RuntimeSemanticsEvaluationResult Result, bool IsCall) CallMember(
        IRuntimeSession session, RuntimeEvaluationContext context, IndexExpressionNode indexExpression, MemberAccessExpressionNode qualified, VBTypedValue owner)
    {
        if (ObjectNotSet(qualified, owner) is { } notSet)
        {
            return (ArgumentsBeforeReceiverError(session, context, indexExpression.Arguments, notSet), true);
        }

        RuntimeSemanticsEvaluationResult returned;
        if (TryResolveInvocableMember(session, context, qualified.Owner, owner, qualified.Member.IdentifierName, ReachedThrough(qualified, context)) is not { } found)
        {
            returned = EvaluateInstanceField(session, context, qualified, owner, qualified.Member.IdentifierName);
            if (!returned.IsSuccess)
            {
                returned = ArgumentsBeforeReceiverError(session, context, indexExpression.Arguments, returned);
            }
        }
        else
        {
            var returnsToBeIndexed = ReturnsToBeIndexed(found.Member, indexExpression.Arguments);
            if (PropertyCalledByAStatement(session, qualified, owner, found.Member, returnsToBeIndexed) is { } refused)
            {
                return (refused, true);
            }

            if (!returnsToBeIndexed)
            {
                return (InvokeProcedure(session, context, found.Member, indexExpression.Arguments, found.Receiver,
                    reachedThrough: ReachedThrough(qualified, context), call: indexExpression), true);
            }

            returned = InvokeProcedure(session, context, found.Member, [], found.Receiver, call: qualified);
        }

        // called late, on an Object or a Variant, the arguments go to IDispatch with the member: an object it returns takes them, at its default member, and
        // what is not an object is error 451, as of a default member (CallDefaultMember; recorded in Excel). A public variable of the object is a member that
        // takes no arguments, and its value is not indexed by them (recorded in Excel).
        return returned.IsSuccess && UnwrappedOwner(owner) is VBObjectValue && UnwrappedOwner(returned.Result!) is not VBObjectValue
            && DeclaredTypeOfOwner(session, context, qualified.Owner ?? context.EnclosingWithTargetExpression) is VBObjectType or VBVariantType
                ? (RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.PropertyLetNotDefinedPropertyGetDidNotReturnObject,
                    indexExpression.SourceLocation, string.Format(Exceptions.VBMemberAccess_TakesNoArguments_Verbose, qualified.Member.IdentifierName))), true)
                : (returned, false);
    }

    // what a member access, or the call of one, evaluates to on an owner already evaluated, which an assignment through what the member returns has in hand.
    internal RuntimeSemanticsEvaluationResult EvaluateMemberOf(IRuntimeSession session, RuntimeEvaluationContext context,
        MemberAccessExpressionNode memberAccess, IndexExpressionNode? call, VBTypedValue owner)
    {
        var assumedBefore = AssumedSoFar;
        var name = memberAccess.Member.IdentifierName;
        var (result, isCall) = call is null
            ? (AccessMember(session, context, memberAccess, owner, name), true)
            : CallMember(session, context, call, memberAccess, owner);
        ObserveMemberAccess(session, context, memberAccess, Tokens.MemberAccess, memberAccess.Owner, owner, name,
            MemberAccessOperationSemanticFlags.Explicit | (isCall && call is not null ? MemberAccessOperationSemanticFlags.ArgumentList : 0),
            assumedBefore, result);
        return isCall || call is null ? result : IndexValue(session, context, call, call, result);
    }

    private RuntimeSemanticsEvaluationResult AccessMember(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess, VBTypedValue owner, string memberName)
    {
        if (ObjectNotSet(memberAccess, owner) is { } notSet)
        {
            return notSet;
        }

        // a Property Get, Function or Sub of the object is an invocation with no arguments of its own; a field is a read.
        return TryResolveInvocableMember(session, context, memberAccess.Owner, owner, memberName, ReachedThrough(memberAccess, context)) is { } found
            ? PropertyCalledByAStatement(session, memberAccess, owner, found.Member, argumentsIndexWhatItReturns: false)
                ?? InvokeProcedure(session, context, found.Member, [], found.Receiver, call: memberAccess)
            : EvaluateInstanceField(session, context, memberAccess, owner, memberName);
    }

    // a member of an object variable that holds no object - never set, or set to Nothing - is error 91: there is no
    // object to find the member on. An As New variable is never in that state when it is referred to, which is what
    // made it the object the member is on.
    // A member of what is neither an object nor a record - what a Variant holds when it holds a number, a String, Empty - is error 424: there is no object
    // to find the member on (MS-VBA, recorded in Excel). What is not known is not judged.
    private static RuntimeSemanticsEvaluationResult? ObjectNotSet(MemberAccessExpressionNode memberAccess, VBTypedValue owner)
        => UnwrappedOwner(owner) switch
        {
            VBObjectValue unset when unset.IsNothing() => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, memberAccess.SourceLocation, Exceptions.VBMemberAccess_ObjectVariableNotSet_Verbose)),
            VBObjectValue or VBUserDefinedTypeValue => null,
            { IsIndeterminate: false } notAnObject when owner is VBVariantValue { IsIndeterminate: false } => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectRequired, memberAccess.SourceLocation, string.Format(Exceptions.VBMemberAccess_ObjectRequired_Verbose,
                    notAnObject.TypeInfo.Name))),
            _ => null,
        };

    // the value a member is accessed on: the expression written before the dot, or the enclosing With block's target.
    private RuntimeSemanticsEvaluationResult EvaluateOwner(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess)
    {
        if (memberAccess.Owner is { } ownerExpression)
        {
            return Evaluate(session, ownerExpression, context);
        }

        // MS-VBAL §5.6.15: invalid with no enclosing With block - static semantics should already
        // have rejected this.
        return context.EnclosingWithTarget is { } withTarget
            ? RuntimeSemanticsEvaluationResult.Success(withTarget)
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    /// <summary>
    /// The member of an object that a qualified call invokes, and the object it is invoked on.
    /// </summary>
    /// <remarks>
    /// Any object the session has an instance record for has one, whether the class is the workspace's or the
    /// library's: the error object is an instance of the library's <c>ErrObject</c>, and finds its members here the
    /// same way. A Property Let or Set of the same name is an assignment's business, not a read's, and is not
    /// considered.
    /// </remarks>
    private static (IRuntimeValue Receiver, VBTypeMemberSymbol Member)? TryResolveInvocableMember(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression, VBTypedValue owner, string memberName,
        ExpressionNode? reachedThrough = null)
    {
        if (UnwrappedOwner(owner) is not VBObjectValue { } objectValue || objectValue.IsNothing()
            || !session.Symbols.TryGetInstance(objectValue.Value, out var instance))
        {
            return null;
        }

        // an object a server holds, reached through an expression declared Object or Variant, is called by the member's name with its arguments as they are
        // written, as MS-VBA's late-bound call of its IDispatch is: the server decides what it takes, whatever a library says its class declares. The member
        // keeps the class's library, so that the execution policy's rules for the class match it.
        if (Execution.External.Automation.LateBinding.IsHeldByAServer(session, instance.ClassModule, objectValue.Value) && IsLateBound(session, context, reachedThrough ?? ownerExpression))
        {
            return (objectValue.RuntimeValue, Execution.External.Automation.LateBinding.MemberOf(
                instance.ClassModule, memberName, RDCore.External.Automation.AutomationInvocation.Get));
        }

        // MS-VBAL §5.3.1.9: "When the target object of an invocation has a declared type that is an interface class of
        // the actual target object's class and the method name is the name of an interface member of that interface
        // class then the actual invoked method is the method defined by the corresponding implemented method declaration
        // of target's object's class."
        if (ImplementationThroughDeclaredInterface(session, context, ownerExpression, instance.ClassModule, memberName) is { } implementation)
        {
            return (objectValue.RuntimeValue, implementation);
        }

        var reachedAs = ClassReachedThrough(session, context, ownerExpression, instance.ClassModule, memberName);
        if (InvocableMemberOf(session, context, reachedAs, memberName, reachedThrough ?? ownerExpression) is { } member)
        {
            return (objectValue.RuntimeValue, member);
        }

        return IsReachedByName(session, objectValue.Value)
            ? (objectValue.RuntimeValue, Execution.External.Automation.LateBinding.MemberOf(instance.ClassModule, memberName, RDCore.External.Automation.AutomationInvocation.Get))
            : null;
    }

    // A server's object answers to the names it has, whatever its library's description declares of its class: the extender MS-VBA wraps a form's control in
    // (Left, SetFocus) is the control's own. A member the class does not declare is reached by name, as a late-bound object's is, and the server answers it or
    // raises 438. Whether the class is extensible does not matter here: it says what compiles on a variable of the class (MS-VBAL §5.6.12), and an Object can
    // hold a worksheet, whose class is not, and name a control on it. A property its library declares no Let or Set of is assigned by name too, and the object
    // answers whether it takes it (a form's StartUpPosition, which VB6 refuses with 382 at run time).
    private static bool IsReachedByName(IRuntimeSession session, VBRuntimeObjectId identity)
        => session.ExternalObjects.TryGet(identity, out var owner, out _) && owner is RDCore.External.Automation.IAutomationServer;

    // MS-VBAL §5.3.1.1, §5.6.3: the members of an object's class that the code in the scope sees, and reaches by name as it reaches them early-bound:
    // a Friend member from the class's own project only; from another, its name is unknown, error 438.
    private static IEnumerable<VBTypeMemberSymbol> InterfaceSeenFrom(
        IRuntimeSession session, RuntimeEvaluationContext context, VBClassModuleSymbol classModule)
        => ProjectVisibility.MembersSeenFrom(classModule.DefaultInterfaceMembers, classModule, ProjectVisibility.ProjectOf(session.Symbols, context.Scope));

    // RD-VBAL §5.3.1.1: the members of the name an access reaches on an object of the class: the ones the code sees and, where the access is late-bound,
    // the other accessors of a property it sees a Public accessor of (ProjectVisibility.MembersReachedLate). It costs more than InterfaceSeenFrom, and
    // types the owner where there is an accessor the code does not see: it is asked where the members seen do not settle the access, or once for its site.
    internal static IReadOnlyList<VBTypeMemberSymbol> MembersReached(
        IRuntimeSession session, RuntimeEvaluationContext context, VBClassModuleSymbol classModule, string memberName, ExpressionNode? reachedThrough)
    {
        var project = ProjectVisibility.ProjectOf(session.Symbols, context.Scope);
        var reached = ProjectVisibility.MembersReachedLate(classModule, memberName, project);
        VBTypeMemberSymbol[] seen = [.. ProjectVisibility.MembersSeenFrom(reached, classModule, project)];
        return seen.Length == reached.Count || IsLateBound(session, context, reachedThrough) ? reached : seen;
    }

    // a member of a class's own interface that a read or a call invokes by name. A Property Let or Set derives from the subroutine's symbol and is not one:
    // reading the property is its Get, which a late-bound access reaches where the code sees the Let or the Set alone (MembersReached).
    // A late-bound object's class declares nothing, and every name reaches the member of that name, which the object answers to or not when it is called.
    // It is the member compiled code calls late-bound (CompiledActivation.InvokedOf).
    internal static VBTypeMemberSymbol? InvocableMemberOf(
        IRuntimeSession session, RuntimeEvaluationContext context, VBClassModuleSymbol classModule, string memberName, ExpressionNode? reachedThrough)
    {
        if (Execution.External.Automation.LateBinding.IsLateBound(classModule))
        {
            return Execution.External.Automation.LateBinding.MemberOf(classModule, memberName, RDCore.External.Automation.AutomationInvocation.Get);
        }

        var seen = InterfaceSeenFrom(session, context, classModule)
            .Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase));
        return PropertyBinding.Bind(seen, PropertyUse.Read) switch
        {
            VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol
                => PropertyBinding.Invoked(MembersReached(session, context, classModule, memberName, reachedThrough)),
            (VBPropertyGetMemberSymbol or VBFunctionMemberSymbol or VBProcedureMemberSymbol) and var member => member,
            _ => null,
        };
    }

    // the same, of the whole interface: for an access bound early, whose name the static semantics found accessible where it is written.
    private static VBTypeMemberSymbol? InvocableMemberOf(VBClassModuleSymbol classModule, string memberName)
        => Execution.External.Automation.LateBinding.IsLateBound(classModule)
            ? Execution.External.Automation.LateBinding.MemberOf(classModule, memberName, RDCore.External.Automation.AutomationInvocation.Get)
            : PropertyBinding.Invoked(
                classModule.DefaultInterfaceMembers.Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The default member of an object - the one a class marks with <c>VB_UserMemId = 0</c> - and the object it is invoked on
    /// (<strong>MS-VBAL §5.6.13</strong>: <c>c(1)</c> is <c>c.Item(1)</c> where <c>Item</c> is the default member of <c>c</c>'s class).
    /// </summary>
    /// <remarks>
    /// The library's classes mark theirs the same way (<c>Collection.Item</c>), so one that is a class of the workspace's and one that is the library's are found alike.
    /// An object reached through an expression declared as a class its own class implements as an interface invokes the member implementing the default
    /// member of that class (<strong>MS-VBAL §5.3.1.9</strong>), as it does any member of it reached that way.
    /// </remarks>
    private static (IRuntimeValue Receiver, VBTypeMemberSymbol Member)? TryResolveDefaultMember(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? reachedThrough, VBObjectValue objectValue)
    {
        if (objectValue.IsNothing() || !session.Symbols.TryGetInstance(objectValue.Value, out var instance))
        {
            return null;
        }

        // one reached through an expression declared as a library's class invokes that class's default member, as MS-VBA binds it early.
        if (DeclaredLibraryClassOf(session, context, reachedThrough, instance.ClassModule) is { } declaredClass && DefaultMemberIn(declaredClass) is { } declaredDefault)
        {
            return (objectValue.RuntimeValue, declaredDefault);
        }

        // a late-bound object's default member is whatever answers to DISPID_VALUE, if anything does.
        if (Execution.External.Automation.LateBinding.IsLateBound(instance.ClassModule))
        {
            return (objectValue.RuntimeValue, ObjectDefaultMember.Of(instance.ClassModule, RDCore.External.Automation.AutomationInvocation.Get)!);
        }

        // the index expression (MS-VBAL §5.6.13), or the dictionary access (§5.6.14), references the default member of the class the expression is declared
        // as; an object of a class that implements that class as an interface invokes the member implementing it.
        if (DeclaredInterfaceOf(session, context, reachedThrough, instance.ClassModule) is { } implementedInterface)
        {
            return DefaultMemberIn(implementedInterface) is { } interfaceMember
                && instance.ClassModule.FindImplementation(implementedInterface, interfaceMember) is { } implementation
                    ? (objectValue.RuntimeValue, implementation)
                    : null;
        }

        var member = DefaultMemberIn(instance.ClassModule);
        return member is null ? null : (objectValue.RuntimeValue, member);
    }

    // the member of a class marked VB_UserMemId = 0: a Property Get, a function or a subroutine, not a Property Let or Set.
    private static VBTypeMemberSymbol? DefaultMemberIn(VBClassModuleSymbol classModule)
        => classModule.DefaultInterfaceMembers.FirstOrDefault(candidate =>
            candidate is VBPropertyGetMemberSymbol or VBFunctionMemberSymbol
                or VBProcedureMemberSymbol and not (VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol)
            && candidate.TryGetProperty(SymbolProperties.UserMemId, out var userMemId) && userMemId == WellKnownDispIds.Value);

    /// <summary>
    /// Whether the class of <paramref name="owner"/> has an enumeration member: a public property or function marked <c>VB_UserMemId = -4</c>
    /// (<strong>MS-VBAL §5.4.2.4</strong>), commonly named <c>_NewEnum</c>.
    /// </summary>
    public static bool HasEnumerationMember(IRuntimeSession session, VBObjectValue owner)
        => !owner.IsNothing() && session.Symbols.TryGetInstance(owner.Value, out var instance) && EnumerationMemberOf(instance.ClassModule) is not null;

    private static VBTypeMemberSymbol? EnumerationMemberOf(VBClassModuleSymbol classModule)
        => Execution.External.Automation.LateBinding.IsLateBound(classModule)
            ? Execution.External.Automation.LateBinding.MemberOf(
                classModule, Execution.External.Automation.LateBinding.EnumerationMemberName, RDCore.External.Automation.AutomationInvocation.Get)
            : classModule.DefaultInterfaceMembers.FirstOrDefault(candidate =>
                candidate is VBPropertyGetMemberSymbol or VBFunctionMemberSymbol
                && candidate.TryGetProperty(SymbolProperties.UserMemId, out var userMemId) && userMemId == WellKnownDispIds.NewEnum);

    /// <summary>
    /// Invokes the enumeration member of <paramref name="owner"/>, the object a <c>For Each</c> over it enumerates with.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the statement.</param>
    /// <param name="owner">The object being enumerated.</param>
    /// <returns>What the member returned, or the error it raised; an internal error when the object has no enumeration member.</returns>
    public RuntimeSemanticsEvaluationResult InvokeEnumerationMember(IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner)
    {
        if (owner.IsNothing() || !session.Symbols.TryGetInstance(owner.Value, out var instance) || EnumerationMemberOf(instance.ClassModule) is not { } member)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        return InvokeProcedure(session, context, member, [], owner.RuntimeValue);
    }

    /// <summary>
    /// Invokes a member of <paramref name="owner"/> that takes no arguments, by name: what a <c>For Each</c> asks an enumerator for.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the statement.</param>
    /// <param name="owner">The object the member is called on.</param>
    /// <param name="memberName">The member's name.</param>
    /// <returns>What the member returned, or the error it raised; <c>438</c> when the object has no such member.</returns>
    public RuntimeSemanticsEvaluationResult InvokeMember(IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, string memberName)
        => TryResolveInvocableMember(session, context, null, owner, memberName) is { } found
            ? InvokeProcedure(session, context, found.Member, [], found.Receiver)
            : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, default, $"The object has no member '{memberName}'."));

    /// <summary>
    /// Invokes a member of <paramref name="owner"/> by name, with arguments the caller makes: what a graphics statement calls on the object it draws on.
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the statement.</param>
    /// <param name="owner">The value the member is called on.</param>
    /// <param name="ownerExpression">The expression the value was reached through, or <see langword="null"/> for none.</param>
    /// <param name="memberName">The member's name.</param>
    /// <param name="arguments">The arguments, in the order of the member's parameters.</param>
    /// <param name="call">The statement that makes the call, which the call is located at.</param>
    /// <returns>What the member returned, or the error it raised; <c>438</c> when the value is no object that has such a member.</returns>
    public RuntimeSemanticsEvaluationResult InvokeMember(IRuntimeSession session, RuntimeEvaluationContext context, VBTypedValue owner, ExpressionNode? ownerExpression,
        string memberName, ImmutableArray<ExpressionNode> arguments, SyntaxNode call)
        => TryResolveInvocableMember(session, context, ownerExpression, owner, memberName) is { } found
            ? InvokeProcedure(session, context, found.Member, arguments, found.Receiver, reachedThrough: ownerExpression, call: call)
            : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, call.SourceLocation, $"The object has no {memberName} method."));

    /// <summary>
    /// Invokes <paramref name="member"/> of <paramref name="owner"/> with the arguments written after its name, as a read of it does: what an assignment to a
    /// member that has no <c>Property Let</c> invokes instead, to assign the default member of what it returns (<strong>MS-VBAL §5.4.3.8</strong>).
    /// </summary>
    /// <param name="session">The session the object lives in.</param>
    /// <param name="context">The scope of the assignment.</param>
    /// <param name="owner">The object the member is invoked on.</param>
    /// <param name="member">The <c>Property Get</c>, <c>Function</c> or <c>Sub</c>.</param>
    /// <param name="arguments">The arguments, as written.</param>
    /// <param name="reachedThrough">The expression the object was reached through, which says whether the call is made through its <c>IDispatch</c>.</param>
    /// <returns>What the member returned, or the error it raised.</returns>
    public RuntimeSemanticsEvaluationResult InvokeOn(
        IRuntimeSession session, RuntimeEvaluationContext context, VBObjectValue owner, VBTypeMemberSymbol member, ImmutableArray<ExpressionNode> arguments,
        ExpressionNode? reachedThrough)
        => InvokeProcedure(session, context, member, arguments, owner.RuntimeValue, reachedThrough: reachedThrough);

    // What the expression an object is reached through is declared as is what decides which of its interfaces a member
    // is a member of: the value carries the object, and nothing of how it was declared. So the declaration is asked of
    // the same rules that type the expression at compile time. It is asked only of an object whose class implements an
    // interface it declares, since for any other the answer would be its own class.
    private static VBTypeMemberSymbol? ImplementationThroughDeclaredInterface(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression, VBClassModuleSymbol actual, string memberName)
    {
        return DeclaredInterfaceOf(session, context, ownerExpression, actual) is { } implementedInterface
            ? ImplementationIn(actual, implementedInterface, memberName)
            : null;
    }

    // the member of a class that implements a member of an interface it implements, by the interface member's name.
    private static VBTypeMemberSymbol? ImplementationIn(VBClassModuleSymbol actual, VBClassModuleSymbol implementedInterface, string memberName)
    {
        // a public variable or a method: not a Property Let or Set, which are an assignment's business, and not an event.
        var named = implementedInterface.Members.Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase)).ToArray();
        var interfaceMember = PropertyBinding.Invoked(named) ?? named.FirstOrDefault(candidate => candidate.Kind == SymbolKindExt.Field);

        return interfaceMember is null ? null : actual.FindImplementation(implementedInterface, interfaceMember);
    }

    // the interface class an expression is declared as, when the object it holds is an instance of a class that implements
    // it and the expression is not declared as that class: what the object's members are looked up in.
    private static VBClassModuleSymbol? DeclaredInterfaceOf(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression, VBClassModuleSymbol actual)
    {
        var lifecycle = ClassLifecycleInterface.Interface.Uri.AbsoluteUri;
        return actual.ImplementedInterfaces.Any(implemented => implemented.Uri.AbsoluteUri != lifecycle)
            && DeclaredClassOf(session, context, ownerExpression) is { } declaredClass
                ? actual.ImplementedInterfaces.FirstOrDefault(implemented => implemented.Uri.AbsoluteUri == declaredClass.Uri.AbsoluteUri)
                : null;
    }

    // the class whose members the names of an access are: the object's own, and the base class where the object is reached by the base class's name (With
    // UserControl), whether that class has the member, or the accessor, or not. A control of the module's designer, which the base class's name reaches where
    // the class has no member of its name, is the object's own. Every lookup of a member by its name in an object's class asks this.
    internal static VBClassModuleSymbol ClassReachedThrough(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? reachedThrough, VBClassModuleSymbol actual, string memberName)
        => actual.BaseClass is not null && DeclaredLibraryClassOf(session, context, reachedThrough, actual) is { } declared
            && session.Symbols.Resolver.ResolveMember(declared, memberName, context.Scope).Symbol?.GetProperty(SymbolProperties.DesignerControl) is not true
                ? declared
                : actual;

    // the library class an expression is declared as, where the object it holds is reached through that class's own members, as MS-VBA binds them early
    // (IsReachedThroughLibraryClass): an assignment and a default member, as a read is.
    private static VBClassModuleSymbol? DeclaredLibraryClassOf(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression, VBClassModuleSymbol actual)
        => (actual.BaseClass is not null || Execution.External.Automation.LateBinding.IsLateBound(actual))
            && DeclaredClassOf(session, context, ownerExpression) is { } declared && IsReachedThroughLibraryClass(actual, declared) ? declared : null;

    // the class an expression an object is reached through is declared as; a with-relative member (`.Area`) is a member of the target of the With block,
    // which is declared as whatever its expression is.
    private static VBClassModuleSymbol? DeclaredClassOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? ownerExpression)
        => DeclaredTypeOfOwner(session, context, ownerExpression ?? context.EnclosingWithTargetExpression) is VBClassType { Symbol: var declared } ? declared : null;

    /// <summary>
    /// What a member of an object that is assigned to is: a field, which is the storage of the object it is a field of, or a
    /// <c>Property Let</c> or <c>Property Set</c>, which the assignment invokes.
    /// </summary>
    /// <param name="Field">The field, when it is one.</param>
    /// <param name="Instance">The object the field is a field of.</param>
    /// <param name="Accessor">The accessor, when it is one.</param>
    /// <param name="Receiver">The object the accessor is invoked on.</param>
    public readonly record struct AssignableMember(
        VBTypeMemberSymbol? Field, IObjectInstance? Instance, VBTypeMemberSymbol? Accessor, IRuntimeValue? Receiver);

    /// <summary>
    /// Finds the member of <paramref name="owner"/> that an assignment to <paramref name="memberAccess"/> writes to
    /// (<strong>MS-VBAL §5.4.3.8</strong>, <strong>§5.4.3.9</strong>).
    /// </summary>
    /// <remarks>
    /// A public variable is the storage it names, and a property is assigned by its <c>Property Let</c>, or by its
    /// <c>Property Set</c> in a <c>Set</c> assignment. Through a declared interface (<strong>§5.3.1.9</strong>) the
    /// accessor is the one the object's class implements it with, and a public variable of the interface, which the
    /// class implements with properties, is assigned through the property that implements it.
    /// <para>
    /// Which member that is depends on the class of the object, and on how the owner is declared, which is the expression's: it is found once for each
    /// member access and class it meets, as the member a bound member expression reads is.
    /// </para>
    /// </remarks>
    /// <param name="session">The session the objects live in.</param>
    /// <param name="context">The scope of the assignment.</param>
    /// <param name="memberAccess">The member access assigned to, whose owner expression says how the object is declared.</param>
    /// <param name="owner">The object.</param>
    /// <param name="isSet">Whether it is a <c>Set</c> assignment.</param>
    /// <returns>The member, or <see langword="null"/> when the object has none that can be assigned.</returns>
    public AssignableMember? ResolveAssignableMember(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess, VBObjectValue owner, bool isSet)
    {
        if (owner.IsNothing() || !session.Symbols.TryGetInstance(owner.Value, out var instance))
        {
            return null;
        }

        var actual = instance.ClassModule;
        var scopes = session.Symbols.Scopes;
        VBTypeMemberSymbol? member;
        bool isAccessor;
        if (_assignmentSites.TryGetValue(memberAccess, out var site) && ReferenceEquals(site.Class, actual) && site.IsSet == isSet && ReferenceEquals(site.Scopes, scopes))
        {
            (member, isAccessor) = (site.Member, site.IsAccessor);
        }
        else
        {
            (member, isAccessor) = AssignableMemberOf(session, context, memberAccess, actual, isSet);
            _assignmentSites[memberAccess] = new AssignmentSite(scopes, actual, isSet, member, isAccessor);
        }

        // an accessor of the class of an object a server holds, reached through an expression declared Object or Variant, is assigned by the member's name, as
        // the member it is read through is called (TryResolveInvocableMember): the server decides what it takes. A member the class declares no accessor of
        // is assigned as it is below, or through the default member of what it returns.
        if (isAccessor && member is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol && !Execution.External.Automation.LateBinding.IsLateBound(actual)
            && Execution.External.Automation.LateBinding.IsHeldByAServer(session, actual, owner.Value) && IsLateBound(session, context, ReachedThrough(memberAccess, context)))
        {
            member = Execution.External.Automation.LateBinding.MemberOf(
                actual, memberAccess.Member.IdentifierName, isSet ? RDCore.External.Automation.AutomationInvocation.Set : RDCore.External.Automation.AutomationInvocation.Let);
        }

        if (member is null && IsReachedByName(session, owner.Value))
        {
            (member, isAccessor) = (Execution.External.Automation.LateBinding.MemberOf(
                actual, memberAccess.Member.IdentifierName, isSet ? RDCore.External.Automation.AutomationInvocation.Set : RDCore.External.Automation.AutomationInvocation.Let), true);
        }

        return member is null ? null
            : isAccessor ? new AssignableMember(null, null, member, owner.RuntimeValue)
            : new AssignableMember(member, instance, null, null);
    }

    // the member each member access was last assigned through, for the class of the object and the kind of assignment it was: the declared type of the
    // owner, which picks the interface, is true of the scopes it was found in.
    private sealed record class AssignmentSite(ScopeTree Scopes, VBClassModuleSymbol Class, bool IsSet, VBTypeMemberSymbol? Member, bool IsAccessor);

    private readonly ConcurrentDictionary<MemberAccessExpressionNode, AssignmentSite> _assignmentSites = new(ReferenceEqualityComparer.Instance);

    // the accessor or the public variable of `actual` an assignment to the member writes through.
    private static (VBTypeMemberSymbol? Member, bool IsAccessor) AssignableMemberOf(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess, VBClassModuleSymbol actual, bool isSet)
    {
        var memberName = memberAccess.Member.IdentifierName;

        // one reached through an expression declared as a library's class is assigned through that class's accessor, as it is read through its member.
        if (DeclaredLibraryClassOf(session, context, memberAccess.Owner, actual) is { } declaredClass)
        {
            var declaredAccessor = PropertyBinding.Assigned(
                declaredClass.Members.Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase)).ToArray(),
                isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget);
            if (declaredAccessor is not null)
            {
                return (declaredAccessor, declaredAccessor is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol);
            }
        }

        // a late-bound object's member is assigned by name: DISPATCH_PROPERTYPUT, or PROPERTYPUTREF for a Set.
        if (Execution.External.Automation.LateBinding.IsLateBound(actual))
        {
            return (Execution.External.Automation.LateBinding.MemberOf(
                actual, memberName, isSet ? RDCore.External.Automation.AutomationInvocation.Set : RDCore.External.Automation.AutomationInvocation.Let), true);
        }

        var access = isSet ? ImplementationAccess.Set : ImplementationAccess.Let;
        if (DeclaredInterfaceOf(session, context, memberAccess.Owner, actual) is { } implementedInterface)
        {
            var interfaceMembers = implementedInterface.Members
                .Where(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase)).ToArray();
            var interfaceMember = PropertyBinding.Assigned(interfaceMembers, isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget);

            if (interfaceMember is not null && actual.FindImplementation(implementedInterface, interfaceMember, access) is { } implementation)
            {
                return (implementation, true);
            }
        }

        var reachedThrough = ReachedThrough(memberAccess, context);
        var reachedAs = ClassReachedThrough(session, context, reachedThrough, actual, memberName);
        var candidates = MembersReached(session, context, reachedAs, memberName, reachedThrough);

        var assigned = PropertyBinding.Assigned(candidates, isSet ? PropertyUse.SetTarget : PropertyUse.LetTarget);
        return (assigned, assigned is VBPropertyLetMemberSymbol or VBPropertySetMemberSymbol);
    }

    /// <summary>
    /// Invokes the <c>Property Let</c> or <c>Property Set</c> an assignment to a property is, with the index arguments written
    /// after the property's name and the value assigned as the last argument (<strong>MS-VBAL §5.3.1.7</strong>).
    /// </summary>
    /// <param name="session">The session the call runs in.</param>
    /// <param name="context">The scope the arguments are written in.</param>
    /// <param name="accessor">The accessor.</param>
    /// <param name="receiver">The object it is invoked on; <see langword="null"/> for a property of a standard module, which is invoked on none.</param>
    /// <param name="indexArguments">The arguments written between the property's name and the assignment.</param>
    /// <param name="value">The value assigned, which is Let- or Set-coerced to the type of the accessor's value parameter.</param>
    /// <param name="source">The expression the value came from, for the location of an error.</param>
    /// <param name="isSet">Whether it is a <c>Set</c> assignment.</param>
    /// <param name="reachedThrough">
    /// For a property of an object, the expression the object was reached through: one reached through an expression declared <c>Object</c> or
    /// <c>Variant</c>, whatever its class, is assigned through its <c>IDispatch</c>, for which a <c>Null</c> is a type mismatch (13), not error 94.
    /// </param>
    public RuntimeSemanticsEvaluationResult InvokeAssignment(
        IRuntimeSession session, RuntimeEvaluationContext context, VBTypeMemberSymbol accessor, IRuntimeValue? receiver,
        ImmutableArray<ExpressionNode> indexArguments, VBTypedValue value, ExpressionNode source, bool isSet, ExpressionNode? reachedThrough = null)
    {
        var borrowed = new List<MemoryAddress>();
        var assigned = false;
        try
        {
            var result = InvokeAssignment(session, context, accessor, receiver, indexArguments, value, source, isSet, borrowed,
                receiver is not null ? reachedThrough : null);
            if (result.IsSuccess && WriteBack(session, context, borrowed) is { } failed)
            {
                return failed;
            }

            assigned = result.IsSuccess;
            return result;
        }
        finally
        {
            GiveBack(session, borrowed, returned: assigned);
        }
    }

    private RuntimeSemanticsEvaluationResult InvokeAssignment(
        IRuntimeSession session, RuntimeEvaluationContext context, VBTypeMemberSymbol accessor, IRuntimeValue? receiver,
        ImmutableArray<ExpressionNode> indexArguments, VBTypedValue value, ExpressionNode source, bool isSet, List<MemoryAddress> borrowed,
        ExpressionNode? reachedThrough)
    {
        var parameters = MemberParameters.Of(accessor);
        parameters = receiver is not null ? MemberParameters.WithoutMe(parameters) : parameters;
        if (ProcedureInvoker is null || LetCoercionProvider is null || parameters.IsEmpty)
        {
            // static semantics rejects a Property Let or Set with no value parameter (VBC09321).
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // the value parameter is the last one, and the ones before it are what the property is indexed by.
        var valueParameter = parameters[^1];
        if (BindArguments(session, context, parameters.RemoveAt(parameters.Length - 1), indexArguments, out var arguments, out _, borrowed,
                indexedThrough: reachedThrough) is { } bindingError)
        {
            return bindingError;
        }

        VBTypedValue coerced;
        if (isSet)
        {
            if (SetCoercion is null)
            {
                return RuntimeSemanticsEvaluationResult.InternalError();
            }

            var setResult = SetCoercion.EvaluateSetCoercion(session, source, value, valueParameter.ResolvedType);
            if (!setResult.IsSuccess)
            {
                return setResult;
            }

            coerced = setResult.Result!;
        }
        else if (valueParameter.ResolvedType is VBVariantType or VBObjectType or VBClassType && HeldObject(value) is { } given && SetCoercion is { } objectCoercion)
        {
            // RD-VBAL §5.4.3.8: MS-VBA gives a Variant value parameter the object a Let assigns as it is, early bound or late bound, where MS-VBAL evaluates
            // it as a simple data value: what happens to it is up to the procedure, or the server (observed in Excel: Range.Value = Nothing is Excel's
            // error 1004, a Dictionary's Item reads the object's default member itself). A value parameter of a class or Object is given the object, or
            // Nothing, as a Set would give it, where MS-VBAL Let-coerces its default member's value to the object type (§5.5.1.2.13: 424, 91 for Nothing).
            var passed = objectCoercion.EvaluateSetCoercion(session, source, given, valueParameter.ResolvedType);
            if (!passed.IsSuccess)
            {
                return passed;
            }

            coerced = passed.Result!;
        }
        else if (GivesNothing(session, context, valueParameter, value, reachedThrough, accessor))
        {
            coerced = VBObjectValue.Nothing;
        }
        else
        {
            // an Enum's array given to another Enum's value parameter is copied (observed in Excel); what a Long() one is given late bound is not recorded.
            var taken = valueParameter.ResolvedType is VBArrayType { ItemType: VBEnumType }
                ? ArrayTakenAs(valueParameter.ResolvedType, value)
                : valueParameter.ResolvedType;
            var letResult = LetCoercionProvider.EvaluateLetCoercionSemantics(
                session.Symbols.Resolver, source,
                new LetCoercionStackFrame(source.Identity, InputIndex.CoercionSourceValue, value, new VBTypeDescValue(taken), ConversionSite.Argument));
            if (!letResult.IsApplicable)
            {
                return RuntimeSemanticsEvaluationResult.InternalError();
            }

            if (!letResult.IsSuccess)
            {
                // reached late bound, an object with no default member given to a parameter of another type is a type mismatch, as the IDispatch the call
                // goes through makes it, and not error 438 (observed in Excel).
                // a value that is no object, given late bound to a value parameter of a class or Object, is a type mismatch too, not error 424 (observed in
                // Excel).
                return RuntimeSemanticsEvaluationResult.Error(
                    valueParameter.ResolvedType is VBObjectType or VBClassType && HeldObject(value) is null
                        && letResult.ErrorInfo!.ErrorId == (int)VBRuntimeErrorId.ObjectRequired && IsLateBound(session, context, reachedThrough)
                        ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, source.SourceLocation, letResult.ErrorInfo.Verbose)
                    : HeldObject(value) is not null && letResult.ErrorInfo!.ErrorId == (int)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod
                        && IsLateBound(session, context, reachedThrough)
                        ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, source.SourceLocation, letResult.ErrorInfo.Verbose)
                        : AsDispatched(session, context, reachedThrough, letResult.ErrorInfo!));
            }

            coerced = letResult.Result!;
        }

        // an assignment copies an array or a record, and nothing has bound that copy yet: it is boxed around itself, as a cell stores one.
        var assignedValue = ObjectReferences.Boxed(coerced);
        IRuntimeValue[] callArguments = receiver is null ? [.. arguments, assignedValue] : [receiver, .. arguments, assignedValue];
        return Bindings is { } bindings
            ? bindings.ForMember(accessor).Call(session.Symbols.Resolver, callArguments)
            : ProcedureInvoker.Invoke(accessor, session.Symbols.Resolver, callArguments);
    }

    // whether a value is an Empty that a late-bound call or Let gives a parameter of a class or Object as Nothing, where an early-bound one is error 424
    // (MS-VBA, observed in Excel). An argument that is a variable holding Empty is a type mismatch instead, which BindValue tells; a Let of one gives Nothing.
    // A member of a library's class takes no Empty: it is a type mismatch (MS-VBA, observed in Excel with MSXML).
    private static bool GivesNothing(IRuntimeSession session, RuntimeEvaluationContext context, VBParameterSymbol parameter, VBTypedValue value,
        ExpressionNode? reachedThrough, VBTypeMemberSymbol? called)
        => parameter.ResolvedType is VBObjectType or VBClassType && !value.IsIndeterminate && UnwrappedOwner(value) is VBEmptyValue { IsIndeterminate: false }
            && IsLateBound(session, context, reachedThrough) && !(called is not null && RuntimeCallableBindingFactory.IsLibraryMember(called));

    // A late-bound Variant/Object member, and a call through a Property/Function/Sub member, are both
    // invocations, not reads - only a Field/Variable-kind member is readable this way.
    private RuntimeSemanticsEvaluationResult EvaluateInstanceField(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode memberAccess, VBTypedValue owner, string memberName)
    {
        // a UDT field is not reached through an instance the session knows about: a UDT has location identity
        // but no instance record, and its fields live on the value itself (MS-VBAL §2.1 - a UDT data value is
        // "a linear concatenation of the aggregated data values"). The value in hand is already everything
        // needed to read one, whether it arrived declared or wrapped in a Variant.
        if (UnwrappedOwner(owner) is VBUserDefinedTypeValue udt)
        {
            // MS-VBAL §2.5.1: a field declared As New is an automatic instantiation variable of the record: never Nothing when it is referred to (MS-VBA,
            // observed in Excel). An array field is read as the array the record holds; each element is created when it is indexed (TryCreateElement).
            if (udt.Fields.FirstOrDefault(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase)) is { } declared
                && declared.GetProperty(SymbolProperties.AutoInstantiated) && declared is not ITypedSymbol { ResolvedType: VBArrayType }
                && udt.GetFieldHandle(memberName) is { } fieldHandle)
            {
                return ReadVariable(session, declared, fieldHandle, referenced: null, isAutoInstantiated: true);
            }

            return udt[memberName] is { } field
                ? RuntimeSemanticsEvaluationResult.Success(field)
                : RuntimeSemanticsEvaluationResult.InternalError();
        }

        // an object held by a Variant - an element of an array of Variant, a Variant parameter - is the object.
        if (UnwrappedOwner(owner) is not VBObjectValue objectValue || objectValue.IsNothing()
            || !session.Symbols.TryGetInstance(objectValue.Value, out var instance))
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var reachedAs = ClassReachedThrough(session, context, ReachedThrough(memberAccess, context), instance.ClassModule, memberName);
        var member = InterfaceSeenFrom(session, context, reachedAs)
            .FirstOrDefault(candidate => string.Equals(candidate.Name, memberName, StringComparison.OrdinalIgnoreCase));

        // an object whose class has no member of the name - late-bound, or reached through a Variant - does not support it: error 438 (MS-VBA).
        // a public variable of the object is read as any variable is: one declared As New is never Nothing when it is referred to (MS-VBAL §2.5.1).
        return member is { Kind: SymbolKindExt.Field or SymbolKindExt.Variable }
            ? ReadVariable(session, member, instance.GetValue(member), referenced: null, member.GetProperty(SymbolProperties.AutoInstantiated))
            : member is null
                ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod,
                    memberAccess.Member.SourceLocation,
                    string.Format(Exceptions.VBMemberAccess_NoSuchMember_Verbose, memberName)))
                : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // a Variant's own TypeInfo mirrors what it wraps while the instance stays a VBVariantValue, so a member
    // access on a Variant holding a UDT has to see past the wrapper - the same unwrapping EvaluateIndex does
    // for a Variant holding an array.
    internal static VBTypedValue UnwrappedOwner(VBTypedValue owner)
    {
        while (owner is VBVariantValue { TypedValue: var wrapped } && wrapped is not null)
        {
            owner = wrapped;
        }

        return owner;
    }

    private RuntimeSemanticsEvaluationResult EvaluateIndex(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, IndexExpressionNode indexExpression)
    {
        // A bare name Callee that resolves to a Sub/Function/Property Get is a call with
        // indexExpression's own arguments (Foo(1, 2), or Call Foo(1, 2)'s own Callee) - checked BEFORE
        // recursing into Evaluate below, which would otherwise reach EvaluateSimpleName's own bare-call
        // path and wrongly invoke it with zero arguments instead of leaving the call to this method,
        // arguments and all. This is also the ONLY way a Function/Property Get recurses into itself:
        // Foo(n - 1) always resolves its own Callee here, never through EvaluateSimpleName's own
        // self-reference check for a bare Foo with no parentheses at all.
        RuntimeSemanticsEvaluationResult calleeResult;
        if (TryResolveCallableSub(session, context, indexExpression.Callee) is { } sub)
        {
            // a function that declares no parameters is not given what follows it in parentheses: it is called, and what it
            // returns is what is indexed - `Items(1)` of a function that returns a Collection.
            if (!ReturnsToBeIndexed(sub, indexExpression.Arguments))
            {
                return InvokeProcedure(session, context, sub, indexExpression.Arguments, call: indexExpression);
            }

            calleeResult = InvokeProcedure(session, context, sub, [], call: indexExpression);
        }

        // a call written on an object - Err.Raise 5, obj.Item(1) - invokes the member the object's class has by that
        // name. The owner is evaluated once, here, because evaluating it again to read the member as an array would
        // repeat whatever it does.
        else if (indexExpression.Callee is MemberAccessExpressionNode { Owner: { } namespaceExpression } namespaced
            && TryClassifyNamespace(session, context, namespaceExpression) is { } qualifier)
        {
            // MS-VBAL §5.6.12: a call of a member of a project or a procedural module - Strings.LenB("42"),
            // VBA.LenB("42") - is a call of the procedure it names, with no object to evaluate and no receiver - and,
            // as by its bare name, a function that declares no parameters is called with none, and what it returns is
            // indexed (MS-VBA: `Module1.Letters(1)`, Excel-verified). Anything else it names is a value, which the
            // arguments then index.
            var member = ResolveNamespaceMember(session, context, qualifier, namespaced);
            if (member is VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
            {
                var procedure = (VBTypeMemberSymbol)member;
                if (!ReturnsToBeIndexed(procedure, indexExpression.Arguments))
                {
                    return InvokeProcedure(session, context, procedure, indexExpression.Arguments, call: indexExpression);
                }

                calleeResult = InvokeProcedure(session, context, procedure, [], call: indexExpression);
            }
            else
            {
                calleeResult = ReadSymbol(session, context, member, nameOfEnclosingFunctionIsItsResult: false, call: indexExpression);
            }
        }
        else if (indexExpression.Callee is MemberAccessExpressionNode qualified)
        {
            var ownerResult = EvaluateOwner(session, context, qualified);
            if (!ownerResult.IsSuccess)
            {
                return ownerResult;
            }

            var assumedBefore = AssumedSoFar;
            var (accessed, isCall) = CallMember(session, context, indexExpression, qualified, ownerResult.Result!);
            ObserveMemberAccess(session, context, qualified, Tokens.MemberAccess, qualified.Owner, ownerResult.Result!, qualified.Member.IdentifierName,
                MemberAccessOperationSemanticFlags.Explicit | (isCall ? MemberAccessOperationSemanticFlags.ArgumentList : 0), assumedBefore, accessed);
            if (isCall)
            {
                return accessed;
            }

            calleeResult = accessed;
        }
        else
        {
            calleeResult = EvaluateIndexed(session, indexExpression.Callee, context);
        }

        return IndexValue(session, context, expression, indexExpression, calleeResult);
    }

    // what the arguments of an index expression do to the value its callee evaluated to, when it is not a call: an element of an array, the default member of
    // an object called with them.
    private RuntimeSemanticsEvaluationResult IndexValue(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, IndexExpressionNode indexExpression, RuntimeSemanticsEvaluationResult calleeResult)
    {
        if (!calleeResult.IsSuccess)
        {
            return calleeResult;
        }

        // a Variant holding an array reports its own TypeInfo as the array's, but stays a VBVariantValue
        // instance - unwrap it here (recursively) so "v(0)" on a Variant-typed array works the same as
        // on a declared one.
        var calleeValue = calleeResult.Result;
        while (calleeValue is VBVariantValue { TypedValue: var wrapped })
        {
            calleeValue = wrapped;
        }

        // what is indexed is not known: it is not known to be an array, nor an object with a default member, nor to be Nothing, and so what is read is not
        // known, and the error it would raise is the assumed value's. The arguments are the code's, and are evaluated as they would be.
        if (calleeResult.Result!.IsIndeterminate && calleeValue is not VBArrayValue)
        {
            var assumedBefore = AssumedSoFar;
            foreach (var argument in indexExpression.Arguments)
            {
                if (EvaluateIndexArgument(session, argument, context) is { IsSuccess: false } failed)
                {
                    return failed;
                }
            }

            var unknown = RuntimeSemanticsEvaluationResult.Success(VBVariantType.TypeInfo.CreateIndeterminateValue());

            // what is not known is still declared: an object that is indexed is a call of its default member, whichever object it is.
            if (Observation is not null && DeclaredTypeOfOwner(session, context, indexExpression.Callee) is { } declared && declared is VBClassType or VBObjectType)
            {
                ObserveMemberAccess(session, context, expression, Tokens.MemberAccess, indexExpression.Callee, calleeResult.Result, null,
                    MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember | MemberAccessOperationSemanticFlags.ArgumentList
                        | (IndexesThroughMoreThanOneDefaultMember(session, declared, indexExpression.Arguments) ? MemberAccessOperationSemanticFlags.Recursive : 0),
                    assumedBefore, unknown);
            }

            return unknown;
        }

        // an object that is indexed is a call of its default member: `c(1)` is `c.Item(1)`.
        if (calleeValue is VBObjectValue indexed)
        {
            var assumedBefore = AssumedSoFar;
            var called = CallDefaultMember(session, context, expression, indexExpression, indexed, out var isRecursive);
            ObserveMemberAccess(session, context, expression, Tokens.MemberAccess, indexExpression.Callee, calleeResult.Result, null,
                MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember | MemberAccessOperationSemanticFlags.ArgumentList
                    | (isRecursive ? MemberAccessOperationSemanticFlags.Recursive : 0),
                assumedBefore, called);
            return called;
        }

        if (calleeValue is not VBArrayValue array)
        {
            return RuntimeSemanticsEvaluationResult.Error(NothingToIndex(expression, calleeValue));
        }

        if (IsTheArrayItself(session, context, indexExpression))
        {
            return calleeResult;
        }

        // `f()()`: a second empty argument list, which MS-VBAL makes invalid, MS-VBA compiles - and when it runs, it is a subscript out of range (observed in
        // Excel).
        if (LanguageCore.Static.Expressions.IndexExpressionStaticSemantics.IsASecondEmptyArgumentList(indexExpression) && DeclaredTypeOfOwner(session, context, indexExpression.Callee) is VBArrayType)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, expression.SourceLocation,
                Exceptions.VBIndex_SecondEmptyArgumentList_Verbose));
        }

        if (EvaluateSubscripts(session, context, indexExpression.Arguments, out var subscripts, out var subscriptsKnown) is { } subscriptFailure)
        {
            return subscriptFailure;
        }

        // a subscript that is not known selects an element that could be any of them, so what is read is not known; the error 9 a subscript
        // that is out of the bounds would raise is the same, and so is the one an array that is not known would: it is not known to happen.
        if (!subscriptsKnown)
        {
            return RuntimeSemanticsEvaluationResult.Success(array.ItemType.CreateIndeterminateValue());
        }

        var element = array[subscripts];

        // a fixed-size array's bounds are its declaration's: a subscript outside them is error 9 whatever the array holds, and what is read out of it is
        // what is assumed.
        if (array is VBFixedSizeArrayValue { IsIndeterminate: true, IsInitialized: true })
        {
            return element is not null
                ? Assumed(RuntimeSemanticsEvaluationResult.Success(element))
                : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, expression.SourceLocation,
                    string.Join(", ", subscripts)));
        }

        if (TryCreateElement(session, context, array, indexExpression.Callee, subscripts, element, out var created))
        {
            return created;
        }

        return element is not null
            ? RuntimeSemanticsEvaluationResult.Success(element)
            : array.IsIndeterminate
                ? RuntimeSemanticsEvaluationResult.Success(array.ItemType.CreateIndeterminateValue())
                : RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, expression.SourceLocation,
                    string.Join(", ", subscripts)));
    }

    // MS-VBAL §2.5.1: each element of an array declared As New is an automatic instantiation variable, which is never Nothing when it is referred to: the
    // reference creates the object, in the element (MS-VBA, Excel-verified).
    private bool TryCreateElement(IRuntimeSession session, RuntimeEvaluationContext context, VBArrayValue array, ExpressionNode callee, int[] subscripts,
        VBTypedValue? element, out RuntimeSemanticsEvaluationResult created)
    {
        if (element is VBObjectValue { } held && held.IsNothing() && !array.IsIndeterminate && array.ItemType is VBClassType { Symbol: { } classModule }
            && IsDeclaredAsNew(session, context, callee) && array.IndexOf(subscripts) is >= 0 and var flat && array.CellAt(flat) is { } cell)
        {
            created = Assumed(AutoInstantiate(session, cell, classModule, isDefaultInstance: false));
            return true;
        }

        created = default!;
        return false;
    }

    // what an element of an array holds, read as a reference to the element reads it: one of an array declared As New that holds Nothing is created. The
    // subscripts are evaluated already, and select an element of the array.
    internal RuntimeSemanticsEvaluationResult ReadElement(
        IRuntimeSession session, RuntimeEvaluationContext context, VBArrayValue array, ExpressionNode callee, int[] subscripts)
    {
        var element = array[subscripts];
        return TryCreateElement(session, context, array, callee, subscripts, element, out var created) ? created
            : element is not null ? RuntimeSemanticsEvaluationResult.Success(element)
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // what a field of an object or of a record holds, read as a reference to the field reads it: one declared As New that holds Nothing is created
    // (MS-VBAL §2.5.1).
    internal RuntimeSemanticsEvaluationResult ReadField(IRuntimeSession session, Symbol field, IBindingHandle handle)
        => field is ITypedSymbol typed
            ? ReadVariable(session, typed, handle, referenced: null, field.GetProperty(SymbolProperties.AutoInstantiated))
            : RuntimeSemanticsEvaluationResult.InternalError();

    // a value that is neither an array nor an object - what a Variant holds when it holds a number or Empty - has nothing to index, read or assigned: a
    // type mismatch (MS-VBA).
    internal static VBRuntimeErrorInfo NothingToIndex(ExpressionNode expression, VBTypedValue? indexed)
        => VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, expression.SourceLocation,
            string.Format(Exceptions.VBIndex_NothingToIndex_Verbose, indexed?.TypeInfo.Name));

    // MS-VBAL 5.6.13.1: an empty argument list, of an array declared as one that was not already given one, is the array itself - `f()` is `f`.
    private static bool IsTheArrayItself(IRuntimeSession session, RuntimeEvaluationContext context, IndexExpressionNode indexExpression)
        => IndexExpressionNode.IsEmptyArgumentList(indexExpression.Arguments)
            && !(indexExpression.Callee is IndexExpressionNode given && IndexExpressionNode.IsEmptyArgumentList(given.Arguments))
            && DeclaredTypeOfOwner(session, context, indexExpression.Callee) is VBArrayType;

    // the array `f()` is, as the expression that names it - `f` - so that it is the variable `f` is; any other expression as it is.
    internal static ExpressionNode TheArrayItself(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
        => expression is IndexExpressionNode whole && IsTheArrayItself(session, context, whole) ? whole.Callee : expression;

    // whether what an index expression indexes is a variable declared As New - an array of automatic instantiation variables - named bare: a local, a field of
    // the module, or of the object whose code this is; or a field of a record, as the record's type declares it.
    private static bool IsDeclaredAsNew(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode callee)
        => callee switch
        {
            SimpleNameExpressionNode name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol is { } variable
                && variable.GetProperty(SymbolProperties.AutoInstantiated),
            MemberAccessExpressionNode access
                => DeclaredTypeOfOwner(session, context, access.Owner ?? context.EnclosingWithTargetExpression) is VBUserDefinedType record
                && record.Fields().FirstOrDefault(
                    field => string.Equals(field.Name, access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase)) is { } declared
                && declared.GetProperty(SymbolProperties.AutoInstantiated),
            _ => false,
        };

    // MS-VBAL §5.6.13: an object of the class it is declared as, given arguments, goes through more than one default member when its default member takes
    // none and returns an object: of a class, or an Object. Where the object is not known, its declared class decides.
    private static bool IndexesThroughMoreThanOneDefaultMember(IRuntimeSession session, VBType declared, ImmutableArray<ExpressionNode> arguments)
        => declared is VBClassType declaredClass
            && CurrentTypes.Of(session.Symbols.Resolver, declaredClass) is { DefaultMember: VBReturningMemberSymbol member }
            && ReturnsToBeIndexed(member, arguments)
            && member.ResolvedType is VBClassType or VBObjectType;

    // a Function or Property Get that declares no parameters, called with arguments: they are not its own, and index what it returns.
    internal static bool ReturnsToBeIndexed(VBTypeMemberSymbol member, ImmutableArray<ExpressionNode> arguments)
    {
        // `F()` is written with an empty argument list, which is not an argument: it is the call itself.
        if (member is not (VBFunctionMemberSymbol or VBPropertyGetMemberSymbol) || arguments.IsDefaultOrEmpty || arguments is [MissingArgumentNode])
        {
            return false;
        }

        // the implicit Me of a member of a class is never written at the call: it is the object the member is called on, or, for one named bare in its class's
        // code (mnuRecent(2) in its form's), the activation's own Me (InvokeProcedureFrom).
        var parameters = MemberParameters.Of(member);
        return parameters.Length == (parameters is [{ IsImplicitMe: true }, ..] ? 1 : 0);
    }

    /// <summary>
    /// Evaluates the subscripts of an element of an array, <c>a(i, j)</c>, to the integers that select it.
    /// </summary>
    /// <param name="session">The session the expressions are evaluated in.</param>
    /// <param name="context">The scope of the expressions.</param>
    /// <param name="arguments">The subscript expressions, one per dimension.</param>
    /// <param name="subscripts">What each evaluated to; empty when evaluating failed.</param>
    /// <returns>The error or internal error that stopped it, or <see langword="null"/> when every subscript has a value.</returns>
    /// <remarks>
    /// Each subscript is let-coerced to <c>Long</c>, as a bound is (<see cref="Statements.ArrayBoundEvaluator"/>): MS-VBAL §5.6.13 only says it selects
    /// the element when it is within its dimension, and MS-VBA rounds a <c>Double</c> to even, reads a <c>String</c> as a number, a <c>Boolean</c> as
    /// <c>0</c>/<c>-1</c>, <c>Empty</c> as <c>0</c>, and raises 6 past the range of a <c>Long</c>, 13 for text that is no number and 94 for <c>Null</c>
    /// (observed in Excel).
    /// </remarks>
    public RuntimeSemanticsEvaluationResult? EvaluateSubscripts(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<ExpressionNode> arguments, out int[] subscripts)
        => EvaluateSubscripts(session, context, arguments, out subscripts, out _);

    /// <inheritdoc cref="EvaluateSubscripts(IRuntimeSession, RuntimeEvaluationContext, ImmutableArray{ExpressionNode}, out int[])"/>
    /// <param name="isKnown">
    /// Whether every subscript is known. When one is not, <paramref name="subscripts"/> holds the value its type assumes in its place, which
    /// selects an element that is no more likely than any other, or none at all.
    /// </param>
    public RuntimeSemanticsEvaluationResult? EvaluateSubscripts(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<ExpressionNode> arguments, out int[] subscripts, out bool isKnown)
    {
        if (_evaluatedSubscripts is { } evaluatedFirst && evaluatedFirst.FindIndex(list => list.Arguments == arguments) is var at and >= 0)
        {
            (_, subscripts, isKnown) = evaluatedFirst[at];
            evaluatedFirst.RemoveAt(at);
            return null;
        }

        subscripts = [];
        isKnown = true;
        var evaluated = new int[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            // a Single, Double or Date subscript is converted to a Long from the extended format it is computed in (MS-VBAL §5.6.9.3).
            var argumentResult = arguments[i] is MissingArgumentNode or NamedArgumentNode or AddressOfExpressionNode
                ? EvaluateIndexArgument(session, arguments[i], context)
                : EvaluateLetCoercedTo(session, arguments[i], VBLongType.TypeInfo, context);
            if (argumentResult is { } failed && !failed.IsSuccess)
            {
                return failed;
            }

            // no subscript: an empty argument list of what is not declared as an array, a Variant that holds one (`v()`), is error 9 (MS-VBA agrees).
            if (argumentResult is null)
            {
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, arguments[i].SourceLocation,
                    Exceptions.VBIndex_MissingSubscript_Verbose));
            }

            var value = argumentResult.Value.Result!;
            if (!TryGetIntegralSubscript(value, out var subscript))
            {
                if (LetCoercionProvider is null)
                {
                    return RuntimeSemanticsEvaluationResult.InternalError();
                }

                var frame = new LetCoercionStackFrame(arguments[i].Identity, InputIndex.CoercionSourceValue,
                    value, new VBTypeDescValue(VBLongType.TypeInfo), ConversionSite.Subscript);
                var coerced = LetCoercionProvider.EvaluateLetCoercionSemantics(session.Symbols.Resolver, arguments[i], frame);
                if (!coerced.IsApplicable)
                {
                    return RuntimeSemanticsEvaluationResult.InternalError();
                }

                if (!coerced.IsSuccess)
                {
                    return RuntimeSemanticsEvaluationResult.Error(coerced.ErrorInfo!);
                }

                if (!TryGetIntegralSubscript(coerced.Result, out subscript))
                {
                    return RuntimeSemanticsEvaluationResult.InternalError();
                }

                value = coerced.Result!;
            }

            isKnown &= !value.IsIndeterminate;
            evaluated[i] = subscript;
        }

        subscripts = evaluated;
        return null;
    }

    /// <summary>
    /// The subscripts of one index list, evaluated: what <see cref="EvaluateSubscripts(IRuntimeSession, RuntimeEvaluationContext,
    /// ImmutableArray{ExpressionNode}, out int[], out bool)"/> gives for <paramref name="Arguments"/>.
    /// </summary>
    /// <param name="Arguments">The subscript expressions of the list.</param>
    /// <param name="Subscripts">What they evaluated to.</param>
    /// <param name="IsKnown">Whether every subscript is known.</param>
    internal readonly record struct EvaluatedSubscripts(ImmutableArray<ExpressionNode> Arguments, int[] Subscripts, bool IsKnown);

    // index lists evaluated before the expression they are written in (WithEvaluatedSubscripts): each is taken, once, in place of evaluating it again.
    private List<EvaluatedSubscripts>? _evaluatedSubscripts;

    /// <summary>
    /// Runs <paramref name="evaluate"/> with index lists already evaluated: an index expression whose arguments are one of them is given its subscripts
    /// instead of evaluating its arguments, once. An assignment to a path through records evaluates its index lists in another order than it navigates
    /// the path in (<see cref="Statements.LetAssignmentEvaluator"/>).
    /// </summary>
    /// <param name="evaluated">The lists, evaluated.</param>
    /// <typeparam name="T">What <paramref name="evaluate"/> returns.</typeparam>
    /// <param name="evaluate">What navigates the expression they are written in.</param>
    /// <returns>What <paramref name="evaluate"/> returned.</returns>
    internal T WithEvaluatedSubscripts<T>(List<EvaluatedSubscripts> evaluated, Func<T> evaluate)
    {
        var before = _evaluatedSubscripts;
        _evaluatedSubscripts = evaluated;
        try
        {
            return evaluate();
        }
        finally
        {
            _evaluatedSubscripts = before;
        }
    }

    // an index list of a path through records, which the assignment evaluated before it navigates the path (WithEvaluatedSubscripts): what a call in it
    // returned is what it evaluated to, and the call is not made again ahead of the rest of the list (EvaluateArgumentsFirst).
    private bool IsAnEvaluatedIndexList(ImmutableArray<ExpressionNode> written)
        => !written.IsDefaultOrEmpty && _evaluatedSubscripts is { } evaluated && evaluated.Exists(list => list.Arguments == written);

    // MS-VBA evaluates the subscripts of an element of an array before it reads the array: an element whose subscript calls a procedure that resizes the
    // array, `a(Grown())`, is the element of the array the variable holds after the call, read, written, opened by a With or passed (observed in Excel,
    // oracle with-subscript-resizes). The subscripts of an element of a variable declared as an array (callee; not a function or a property that returns
    // one, whose arguments are its own) are evaluated here, unless none of them can run code, and taken by the EvaluateSubscripts that reads the element
    // (WithEvaluatedSubscripts), until the scope returned is disposed. An index list an assignment evaluated already (IsAnEvaluatedIndexList) is not
    // evaluated again. An object that is indexed is a call of its default member, given the arguments as a call is, which evaluates them after the object.
    internal SubscriptsEvaluatedFirst EvaluateSubscriptsFirst(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode callee,
        ImmutableArray<ExpressionNode> arguments, ImmutableArray<BoundNode> bound, out RuntimeSemanticsEvaluationResult? failure)
    {
        failure = null;
        if (IsAnEvaluatedIndexList(arguments) || !MayResizeTheArray(session, context, callee, arguments, bound))
        {
            return default;
        }

        failure = EvaluateSubscripts(session, context, arguments, out var subscripts, out var isKnown);
        if (failure is not null)
        {
            return default;
        }

        (_evaluatedSubscripts ??= []).Add(new EvaluatedSubscripts(arguments, subscripts, isKnown));
        return new SubscriptsEvaluatedFirst(this, arguments);
    }

    // whether the subscripts of an element of callee can run code that resizes the array before it is read: callee is a variable declared as an array, and
    // one of them is not known to run no code (bound: the arguments bound, when they are). An empty argument list, `a()`, read as one missing argument, is
    // no subscript: the array itself, or a second empty list's error 9 (IndexValue).
    private bool MayResizeTheArray(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode callee, ImmutableArray<ExpressionNode> arguments,
        ImmutableArray<BoundNode> bound)
        => !arguments.IsDefaultOrEmpty && !IndexExpressionNode.IsEmptyArgumentList(arguments)
            && !(bound.IsDefault ? RunNoCode(session, arguments, context) : bound.All(RunsNoCode))
            && DeclaredTypeOf(session, callee, context) is VBArrayType && DenotesAVariable(session, context, callee);

    private bool RunNoCode(IRuntimeSession session, ImmutableArray<ExpressionNode> arguments, RuntimeEvaluationContext context)
        => arguments.All(argument => RunsNoCode(BoundTreeOf(session, argument, context)));

    // whether evaluating a subscript can run no code: a literal, a variable of an intrinsic type that is not a Variant (an object or a Variant is let-coerced
    // through a default member), and an operation on those.
    private static bool RunsNoCode(BoundNode subscript) => subscript switch
    {
        BoundLiteral => true,
        BoundVariable { Variable: ITypedSymbol { ResolvedType: VBBooleanType or VBByteType or VBCurrencyType or VBDateType or VBDoubleType or VBIntegerType
            or VBLongLongType or VBLongType or VBSingleType or VBStringType } } => true,
        BoundBinary binary => RunsNoCode(binary.Left) && RunsNoCode(binary.Right),
        BoundUnary unary => RunsNoCode(unary.Operand),
        _ => false,
    };

    /// <summary>
    /// The subscripts <see cref="EvaluateSubscriptsFirst"/> evaluated, until the element they select is read: disposed, it takes them back when they were not.
    /// </summary>
    internal readonly struct SubscriptsEvaluatedFirst(RuntimeExpressionEvaluator evaluator, ImmutableArray<ExpressionNode> arguments) : IDisposable
    {
        public void Dispose()
        {
            var taken = arguments;
            if (!taken.IsDefault && evaluator._evaluatedSubscripts is { } evaluated && evaluated.FindIndex(list => list.Arguments == taken) is var at and >= 0)
            {
                evaluated.RemoveAt(at);
            }
        }
    }

    private static VBTypeMemberSymbol? TryResolveCallableSub(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode callee)
    {
        if (callee is not SimpleNameExpressionNode simpleName)
        {
            return null;
        }

        var result = session.Symbols.Resolver.ResolveValue(simpleName, ScopeKind.Local, context.Scope);
        return result.Symbol is VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol
            ? (VBTypeMemberSymbol)result.Symbol
            : null;
    }

    /// <summary>
    /// Invokes what <paramref name="callee"/> names (a procedure, or the default member of an object), with
    /// <paramref name="argumentNodes"/> as its arguments (<strong>MS-VBAL §5.4.2.1</strong>).
    /// </summary>
    /// <param name="session">The session the call runs in.</param>
    /// <param name="context">The scope the callee and its arguments resolve from.</param>
    /// <param name="callee">The call target.</param>
    /// <param name="argumentNodes">The call's arguments.</param>
    /// <returns>What the callee returned, or the error the call raised.</returns>
    /// <remarks>
    /// For the bare call statement, whose argument list belongs to the statement rather than to any
    /// expression under it — <c>Foo 1, 2</c>, which MS-VBAL grants no parenthesized <c>lExpression</c>
    /// equivalent. Every parenthesized shape carries its arguments inside the callee's own
    /// <c>IndexExpressionNode</c> and reaches the same invocation through <c>Evaluate</c> instead.
    /// </remarks>
    public RuntimeSemanticsEvaluationResult Invoke(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode callee, ImmutableArray<ExpressionNode> argumentNodes)
    {
        // a call by the bare name of a procedure is the same call written without parentheses, bound once with its arguments: the procedure the name
        // resolves to, and how each argument is passed.
        if (callee is SimpleNameExpressionNode && BoundTreeOf(session, StatementCall(callee, argumentNodes), context) is BoundCall { Procedure: VBTypeMemberSymbol bound } call)
        {
            return InvokeProcedure(session, context, bound, argumentNodes, boundArguments: call.BoundArguments, call: callee);
        }

        if (TryResolveCallableSub(session, context, callee) is { } procedure)
        {
            return InvokeProcedure(session, context, procedure, argumentNodes, call: callee);
        }

        // a call on an object (`c 1`, its default member) or on a member of one (`Err.Raise 5`) is the same call written without parentheses: the same
        // expression every time the statement runs, so that what is known of it once (its binding) is known the next time.
        return Evaluate(session, StatementCall(callee, argumentNodes), context);
    }

    /// <summary>
    /// Evaluates what a call statement calls, and discards what it returns (<strong>MS-VBAL §5.4.2.1</strong>).
    /// </summary>
    /// <param name="session">The session the statement runs in.</param>
    /// <param name="context">The context the statement is evaluated in.</param>
    /// <param name="call">The statement.</param>
    /// <returns>What the call returned, or the error it raised.</returns>
    /// <remarks>
    /// A call statement calls a subroutine or a function, and a property is neither: a <c>Property Get</c> of a class of the workspace that the statement
    /// names on an object bound late is run-time error 450, and the <c>Property Get</c> is not called (recorded in Excel). One bound early is a compile error.
    /// </remarks>
    internal RuntimeSemanticsEvaluationResult EvaluateCallStatement(IRuntimeSession session, RuntimeEvaluationContext context, CallStatementNode call)
    {
        switch (call.Callee)
        {
            case MemberAccessExpressionNode named:
                _calledByStatements.TryAdd(named, !call.Arguments.IsEmpty);
                break;
            case IndexExpressionNode { Callee: MemberAccessExpressionNode indexed } when call.IsExplicitCall:
                _calledByStatements.TryAdd(indexed, false);
                break;
        }

        switch (call.Callee)
        {
            case MemberAccessExpressionNode when !call.Arguments.IsEmpty:
                _statementCallNodes.TryAdd(StatementCall(call.Callee, call.Arguments), 0);
                break;
            case IndexExpressionNode index when call.Arguments.IsEmpty:
                _statementCallNodes.TryAdd(index, 0);
                break;
        }

        return call.Arguments.IsEmpty ? Evaluate(session, call.Callee, context) : Invoke(session, context, call.Callee, call.Arguments);
    }

    // the call expression of each call statement that calls a member of an object with arguments, whose target is evaluated as a statement's
    // (ArgumentOrder.TargetCallsIn).
    private readonly ConcurrentDictionary<IndexExpressionNode, byte> _statementCallNodes = new(ReferenceEqualityComparer.Instance);

    // the member a call statement names on an object, and whether the arguments are the statement's own (`o.Item 1`) rather than those of an index expression
    // (`Call o.Item(1)`): by the callee's node, one statement each.
    private readonly ConcurrentDictionary<MemberAccessExpressionNode, bool> _calledByStatements = new(ReferenceEqualityComparer.Instance);

    // argumentsIndexWhatItReturns: with Call, an argument list a parameterless Property Get cannot take indexes the object it returns (MS-VBAL §5.6.13), and
    // what the statement calls is that object's default member.
    private RuntimeSemanticsEvaluationResult? PropertyCalledByAStatement(
        IRuntimeSession session, MemberAccessExpressionNode access, VBTypedValue owner, VBTypeMemberSymbol member, bool argumentsIndexWhatItReturns)
        => member is VBPropertyGetMemberSymbol
            && _calledByStatements.TryGetValue(access, out var argumentsAreTheStatements)
            && (argumentsAreTheStatements || !argumentsIndexWhatItReturns)
            && UnwrappedOwner(owner) is VBObjectValue objectValue
            && session.Symbols.TryGetInstance(objectValue.Value, out var instance)
            && !Execution.External.Automation.LateBinding.IsLateBound(instance.ClassModule)
            && !SymbolProperties.IsOfALibraryProject(instance.ClassModule)
                ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment,
                    access.SourceLocation,
                    $"'{member.Name}' is a property, which a call statement does not call."))
                : null;

    private IndexExpressionNode StatementCall(ExpressionNode callee, ImmutableArray<ExpressionNode> argumentNodes)
        => _statementCalls.GetOrAdd(callee, static (node, arguments) => new IndexExpressionNode(node.Identity, node.SourceLocation, node, arguments),
            argumentNodes);

    // the call expression of each call statement written on an object, by its callee (one statement, one callee node): the evaluator lives one execution.
    private readonly ConcurrentDictionary<ExpressionNode, IndexExpressionNode> _statementCalls = new(ReferenceEqualityComparer.Instance);

    // boundArguments: how each argument is passed, bound with the call, for the parameters of the very procedure invoked; null when it was not bound.
    // reachedThrough: for a call on an object, the expression the object was reached through (IsLateBound, AsDispatched).
    // call: the call expression, which the activation that makes the call is located at while the callee runs (CallStackFrame.EnterCall); null for a call
    // that is written nowhere - a default member, an enumerator - which is located by its statement. A call made while the arguments of this one are
    // evaluated is located at its own, until it returns.
    private RuntimeSemanticsEvaluationResult InvokeProcedure(IRuntimeSession session, RuntimeEvaluationContext context, VBTypeMemberSymbol procedure,
        ImmutableArray<ExpressionNode> argumentNodes, IRuntimeValue? receiver = null, ImmutableArray<BoundArgument>? boundArguments = null,
        ExpressionNode? reachedThrough = null, SyntaxNode? call = null)
    {
        var caller = session.CallStack.Current as CallStackFrame;
        var before = caller?.EnterCall(call?.SourceLocation) ?? default;
        try
        {
            return InvokeProcedureFrom(session, context, procedure, argumentNodes, receiver, boundArguments, reachedThrough);
        }
        finally
        {
            caller?.LeaveCall(before);
        }
    }

    private RuntimeSemanticsEvaluationResult InvokeProcedureFrom(IRuntimeSession session, RuntimeEvaluationContext context, VBTypeMemberSymbol procedure,
        ImmutableArray<ExpressionNode> argumentNodes, IRuntimeValue? receiver, ImmutableArray<BoundArgument>? boundArguments, ExpressionNode? reachedThrough)
    {
        if (receiver is null && ElementLoadOf(session, context, procedure, argumentNodes) is { } elementLoad)
        {
            (procedure, argumentNodes, boundArguments) = elementLoad;
        }

        // a member of a late-bound object called with named arguments is told their names, as MS-VBA tells the server through IDispatch.
        if (argumentNodes.Any(argument => argument is NamedArgumentNode) && Execution.External.Automation.LateBinding.IsLateBoundMember(procedure))
        {
            procedure = Execution.External.Automation.LateBinding.WithArgumentNames(
                procedure, [.. argumentNodes.OfType<NamedArgumentNode>().Select(named => named.Name)]);
            boundArguments = null;
        }

        var allParameters = MemberParameters.Of(procedure);

        // MS-VBAL §5.6.10: a member of the class whose code is running, named bare - `Helper`, `Twice(3)`, a Property Get read by its name - is a member
        // of the current instance, and is invoked on it: the call is made on the activation's own Me.
        if (receiver is null && allParameters is [{ IsImplicitMe: true }, ..]
            && session.Symbols.Resolver.ResolveValue(Tokens.Me, ScopeKind.Local, context.Scope).Symbol is { } me)
        {
            receiver = new VBObjectValue(session.Symbols.Resolver.GetValue(me)).RuntimeValue;
        }

        // a call made on an object supplies its own implicit Me (parameter 0), so the arguments written at the call
        // site map onto the parameters after it - made once for each member.
        var parameters = receiver is not null && allParameters is [{ IsImplicitMe: true }, ..]
            ? _parametersAfterMe.TryGetValue(procedure, out var afterMe) ? afterMe : _parametersAfterMe.GetOrAdd(procedure, allParameters.RemoveAt(0))
            : allParameters;
        if (ProcedureInvoker is null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // a procedure whose parameters are all scalars passed by value is given its arguments as payloads.
        // arguments bound for other parameters - of a procedure the call was not bound to - are not these.
        if (boundArguments is { } bound && bound.Length != parameters.Length)
        {
            boundArguments = null;
        }

        if (receiver is null && TryInvokeScalars(session, context, procedure, parameters, argumentNodes, boundArguments, out var direct))
        {
            return direct;
        }

        // most calls borrow nothing: the list is the one the last call left, a call made while another binds its arguments has one of its own.
        var borrowed = Interlocked.Exchange(ref _spareBorrowed, null) ?? [];
        var called = false;
        try
        {
            var external = procedure is VBExternalFunctionMemberSymbol or VBExternalSubMemberSymbol;

            // a native function is given no array: it is refused, before an argument is evaluated or any call made. The one that gives the address of an
            // array variable is answered here, and its library is not loaded.
            if (external && !argumentNodes.IsDefaultOrEmpty
                && parameters.FirstOrDefault(parameter => parameter.ResolvedType is VBArrayType) is { } arrayParameter)
            {
                if (LanguageCore.Flow.SessionAddressSites.GivesArrayAddress(procedure)
                    && AddressOfArray(session, context, (VBExternalFunctionMemberSymbol)procedure, arrayParameter, argumentNodes[0], borrowed) is { } answered)
                {
                    return answered;
                }

                return Execution.External.Native.NativeRefusals.ArrayNotPassed(procedure.Name, arrayParameter, argumentNodes[0].SourceLocation);
            }

            // nor a procedure's address: native code would call it, and runs none of the session's code.
            if (external && !argumentNodes.IsDefaultOrEmpty && AddressOfGiven(parameters, argumentNodes) is var (addressNode, addressParameter))
            {
                return Execution.External.Native.NativeRefusals.AddressOfNotPassed(procedure.Name, addressParameter, addressNode.SourceLocation);
            }

            if (BindArguments(session, context, parameters, argumentNodes, out var arguments, out var argumentsKnown, borrowed,
                    external: external, cellReferences: InvokerOf(procedure) is not null, boundArguments: boundArguments,
                    anyByAddress: !external && procedure.GetProperty(SymbolProperties.ExternalTarget) is not null,
                    reachedThrough: reachedThrough, called: procedure)
                is { } bindingError)
            {
                return bindingError;
            }

            IRuntimeValue[] callArguments = receiver is null ? arguments : [receiver, .. arguments];

            // through a binding rather than straight to the invoker: whether this member's code is the workspace's
            // is the factory's decision, and a call site has no business knowing.
            var returned = Bindings is { } bindings
                ? bindings.ForMember(procedure).Call(session.Symbols.Resolver, callArguments)
                : ProcedureInvoker.Invoke(procedure, session.Symbols.Resolver, callArguments);
            if (returned.IsSuccess && WriteBack(session, context, borrowed) is { } failed)
            {
                return failed;
            }

            called = returned.IsSuccess;
            return argumentsKnown ? returned : NotKnown(returned);
        }
        finally
        {
            GiveBack(session, borrowed, returned: called);
            borrowed.Clear();
            Volatile.Write(ref _spareBorrowed, borrowed);
        }
    }

    // what a Declare that gives the address of an array variable returns (SessionAddressSites.GivesArrayAddress): the address of the slot of the dynamic
    // array the argument names - a variable, a parameter, a field of a record - which VarPtr would give of a variable of another type. An address the
    // declared type has no room for is error 6, not half an address. None, for the call to be refused, of anything else: a fixed-size array's address is its
    // first element's, and in address mode an address native code could not use is not given.
    private RuntimeSemanticsEvaluationResult? AddressOfArray(IRuntimeSession session, RuntimeEvaluationContext context, VBExternalFunctionMemberSymbol procedure,
        VBParameterSymbol parameter, ExpressionNode argument, List<MemoryAddress> borrowed)
    {
        // an analysis knows no address, as it knows none an outside function returns (OutsideWorldCallProvider).
        if (AssumesVariables || Observation is not null)
        {
            Observation?.Assume();
            return RuntimeSemanticsEvaluationResult.Success(procedure.ResolvedType.CreateIndeterminateValue());
        }

        if (argument is NamedArgumentNode named)
        {
            if (!string.Equals(named.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            argument = named.Value;
        }

        // the place is found as VarPtr's argument is, whose parameter is As Any.
        if (!TryResolveByRefArgument(session, context, argument, parameter with { ResolvedType = VBUnknownType.TypeInfo }, borrowed, out var slot,
                out var evaluated, anyByAddress: true))
        {
            return evaluated is { IsSuccess: false } ? evaluated : null;
        }

        if (session.Storage is not Execution.Memory.SessionStorage storage || !storage.HoldsDynamicArray(slot.Value)
            || storage.GivesProcessAddresses && !storage.TryGetProcessAddress(slot.Value, out _))
        {
            return null;
        }

        Execution.External.Native.SessionTrustedLibraries.AddressGiven(session, procedure.Name);
        var given = new StdLib.StdHidden(session).VarPtr(new VBLongLongValue(slot.Value.Value));
        if (given is not { IsSuccess: true, Result: { } pointer })
        {
            return null;
        }

        // a Long where a pointer has 32 bits.
        var address = pointer is VBLongValue narrow ? narrow.Value : ((VBLongLongValue)pointer).Value;

        return procedure.ResolvedType is VBLongType && address is < int.MinValue or > int.MaxValue
            ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.Overflow, argument.SourceLocation,
                Exceptions.LetCoercionRuntimeErrorExceptionOverflow_Verbose))
            : RuntimeSemanticsEvaluationResult.Success(Execution.External.Native.NativeValues.Typed(address, procedure.ResolvedType));
    }

    // the first argument written as AddressOf, with the parameter it is given to (by position, or by the name it is written with); null when none is.
    private static (AddressOfExpressionNode Node, VBParameterSymbol Parameter)? AddressOfGiven(
        ImmutableArray<VBParameterSymbol> parameters, ImmutableArray<ExpressionNode> argumentNodes)
    {
        for (var i = 0; i < argumentNodes.Length; i++)
        {
            var named = argumentNodes[i] as NamedArgumentNode;
            if ((named?.Value ?? argumentNodes[i]) is not AddressOfExpressionNode addressOf)
            {
                continue;
            }

            var parameter = named is not null
                ? parameters.FirstOrDefault(candidate => string.Equals(candidate.Name, named.Name, StringComparison.OrdinalIgnoreCase))
                : i < parameters.Length ? parameters[i] : null;
            if (parameter is not null)
            {
                return (addressOf, parameter);
            }
        }

        return null;
    }

    private List<MemoryAddress>? _spareBorrowed;

    private static readonly string LoadTarget = GlobalTargetOf(nameof(IStdGlobalClass.Load));
    private static readonly string UnloadTarget = GlobalTargetOf(nameof(IStdGlobalClass.Unload));

    private static string GlobalTargetOf(string member) => StdLibSymbolReader.ExternalTargetOf(typeof(IStdGlobalClass), member);

    // Load and Unload of an element of a Visual Basic 6.0 control array (Load mnuRecent(3)) do not reach the element, which does not exist before Load: they call
    // the Global's members for an element (IStdGlobalClass.LoadElement), given the array and the index, which bind as their parameters do: the array by value,
    // the index let-coerced to Integer. Null for any other call.
    private (VBTypeMemberSymbol, ImmutableArray<ExpressionNode>, ImmutableArray<BoundArgument>?)? ElementLoadOf(
        IRuntimeSession session, RuntimeEvaluationContext context, VBTypeMemberSymbol procedure, ImmutableArray<ExpressionNode> argumentNodes)
    {
        if (argumentNodes is not [IndexExpressionNode { Arguments: [not (NamedArgumentNode or MissingArgumentNode)] } element]
            || procedure.GetProperty(SymbolProperties.ExternalTarget) is not { } target || target != LoadTarget && target != UnloadTarget
            || DeclaredTypeOfOwner(session, context, element.Callee) is not { } declared || FormControlArray.ElementOf(declared) is null
            || session.Symbols.Resolver.ResolveValue(target == LoadTarget ? LoadElementName : UnloadElementName, ScopeKind.Local, context.Scope).Symbol
                is not VBTypeMemberSymbol elementMember)
        {
            return null;
        }

        return (elementMember, _elementLoads.GetOrAdd(element, static node => [node.Callee, node.Arguments[0]]), null);
    }

    private const string LoadElementName = "_LoadElement";
    private const string UnloadElementName = "_UnloadElement";

    // the arguments of each Load or Unload of an element, by its index expression (one statement, one node): the array, then the index.
    private readonly ConcurrentDictionary<IndexExpressionNode, ImmutableArray<ExpressionNode>> _elementLoads = new(ReferenceEqualityComparer.Instance);

    // whether a member of an object is reached through an expression declared Object or Variant, whatever its object is: MS-VBA's late-bound call, through
    // the object's IDispatch. Asked of an error, as AsDispatched asks, and once for the order of a call site with no bound arguments (OrderOf), so that a
    // call that binds pays for the static evaluation at most once for its call site.
    internal static bool IsLateBound(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? reachedThrough)
        => reachedThrough is not null && DeclaredTypeOfOwner(session, context, reachedThrough) is VBObjectType or VBVariantType;

    // MS-VBA calls a member of an object that is reached late-bound - through an expression declared Object or Variant - by the object's IDispatch, which is
    // given each argument as a Variant and converts it to the type of the parameter with VariantChangeType: Null converts to none, a type mismatch (13),
    // where the let-coercion of a call bound to the member is "Invalid use of Null" (94). Observed in Excel, of the workspace's classes (a Property Let's
    // value, a method's ByVal and ByRef arguments, an index) and of the standard library's (RegExp, MatchCollection, SubMatches, ErrObject, Scripting's
    // Dictionary); the same calls early-bound are 94. reachedThrough is the expression the object was reached through. Asked only of an error, so that a
    // call that binds pays nothing for it.
    private static IVBRaisableError AsDispatched(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode? reachedThrough, IVBRaisableError error)
        => error.ErrorId == (int)VBRuntimeErrorId.InvalidUseOfNull && reachedThrough is not null
            && DeclaredTypeOfOwner(session, context, reachedThrough) is VBObjectType or VBVariantType
            ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, error.Location, Exceptions.VBArgument_NullThroughDispatch_Verbose)
            : error;

    // the expression the object a member access is on was reached through: the owner written before the dot, the target of the enclosing With block for one
    // that names none.
    internal static ExpressionNode? ReachedThrough(MemberAccessExpressionNode memberAccess, RuntimeEvaluationContext context)
        => memberAccess.Owner ?? context.EnclosingWithTargetExpression;

    private readonly ConcurrentDictionary<VBTypeMemberSymbol, ImmutableArray<VBParameterSymbol>> _parametersAfterMe = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// What a call made with an argument that is not known returns: the value it returned, which is not known either
    /// (<see cref="VBTypedValue.IsIndeterminate"/>).
    /// </summary>
    /// <remarks>
    /// An analysis runs the standard library for real, and an argument that is not known reaches it as the value its type assumes in its place, which
    /// carries no knowledge: the library computes as it would for that value, and what it returns is derived from an assumed value - a stand-in, not a
    /// fact about the code. A call that returns nothing has nothing to be known, and an error the call raised is returned as it was raised.
    /// <para>
    /// 👉 A call that is made with no argument, or with arguments that are all known, returns what the callee returned, known or not as the callee says.
    /// </para>
    /// </remarks>
    private static RuntimeSemanticsEvaluationResult NotKnown(RuntimeSemanticsEvaluationResult returned)
        => returned is { IsSuccess: true, Result: { } value } && value is not VBVoidValue
            ? RuntimeSemanticsEvaluationResult.Success(value.AsIndeterminate())
            : returned;

    /// <summary>
    /// Raises <paramref name="eventName"/>, an event of the class of the object whose code this is, on that object
    /// (<strong>MS-VBAL §5.4.2.20</strong>): the procedures that handle it are invoked, in the order their
    /// <c>WithEvents</c> variables were assigned, with the arguments written after the event's name.
    /// </summary>
    /// <remarks>
    /// The arguments are evaluated once, whatever the number of handlers. A <c>ByRef</c> event parameter whose argument
    /// is a variable is aliased to it, which is what makes the value one handler leaves in it the one the next
    /// handler starts with, and the one the raiser finds afterwards. An error a handler leaves unhandled stops the
    /// invocations and ends the program: no <c>On Error</c> of the raiser, or of what called it, handles it.
    /// <para>
    /// A <c>ByRef</c> parameter whose argument is not a variable is given a location of its own for the handlers of the one event, so the value one
    /// leaves in it is the next one's argument too.
    /// </para>
    /// </remarks>
    /// <param name="session">The session the event is raised in.</param>
    /// <param name="context">The scope of the <c>RaiseEvent</c> statement, from which <c>Me</c> is the source.</param>
    /// <param name="eventName">The name of the event.</param>
    /// <param name="argumentNodes">The event arguments, as written.</param>
    public RuntimeSemanticsEvaluationResult RaiseEvent(
        IRuntimeSession session, RuntimeEvaluationContext context, string eventName, ImmutableArray<ExpressionNode> argumentNodes)
    {
        if (ProcedureInvoker is null
            || EventAttachments.MeOf(session, context) is not { } source
            || !session.Symbols.TryGetInstance(source, out var live)
            || EventOf(live.ClassModule, eventName) is not { } raised)
        {
            // static semantics rejects a RaiseEvent outside a class module and one of an event it does not declare.
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // the elements of arrays passed by reference are given back with the temporaries, once every handler has run; most events have none of either, and
        // the list is the one the last raise left.
        var temporaries = Interlocked.Exchange(ref _spareBorrowed, null) ?? [];
        List<(MemoryAddress Address, Execution.ObjectReferences.Held Given)>? locations = null;
        var raisedAll = false;
        try
        {
            if (BindArguments(session, context, raised.Parameters, argumentNodes, out var arguments, out _, temporaries, raisedOn: source) is { } bindingError)
            {
                return bindingError;
            }

            // MS-VBAL §5.4.2.20: the next invocation's argument for a ByRef parameter is what the parameter last contained.
            // An argument that names a variable is that variable; any other has nowhere to be left a value in, so it is
            // given a location of its own for the handlers of this one event.
            for (var i = 0; i < raised.Parameters.Length; i++)
            {
                var parameter = raised.Parameters[i];
                if (RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) && parameter is not ParamArrayParameterSymbol
                    && arguments[i] is not VBRuntimeReference
                    && new ValueBindingHandle(arguments[i]) is var location
                    && session.Storage.TryAllocate(parameter.ResolvedType.DefaultValue.Size, location, out var temporary))
                {
                    // one that can hold an object lets go of what the handlers left in it once they ran; any other is only an address to free.
                    if (Execution.ObjectReferences.CanHoldAnObject(parameter.ResolvedType))
                    {
                        (locations ??= []).Add((temporary, Execution.ObjectReferences.HeldIn(session, location)));
                    }
                    else
                    {
                        temporaries.Add(temporary);
                    }

                    arguments[i] = new VBRuntimeReference(temporary);
                }
            }

            // the subscribers are the list as the raise starts: a handler that attaches or detaches one changes what the next raise reads.
            using (Execution.Frames.RuntimeCallStack.Begins(session.CallStack, Execution.Frames.StackFloorKind.Event))
            {
                foreach (var subscription in session.Objects.EventSubscribers(source))
                {
                    if (!session.Symbols.TryGetInstance(subscription.Subscriber, out var subscriber)
                        || subscription.Variable is not VBTypeMemberSymbol variable
                        || HandlerOf(subscriber.ClassModule, variable, raised, session.Symbols.Resolver) is not { } handler)
                    {
                        continue;
                    }

                    IRuntimeValue[] callArguments = [new VBObjectValue(subscription.Subscriber).RuntimeValue, .. arguments];
                    var handled = Bindings is { } bindings
                        ? bindings.ForMember(handler).Call(session.Symbols.Resolver, callArguments)
                        : ProcedureInvoker.Invoke(handler, session.Symbols.Resolver, callArguments);
                    if (!handled.IsSuccess)
                    {
                        return handled;
                    }
                }
            }

            if (WriteBack(session, context, temporaries) is { } failed)
            {
                return failed;
            }

            raisedAll = true;
            return RuntimeSemanticsEvaluationResult.Success(VBVoidValue.Void);
        }
        finally
        {
            GiveBack(session, temporaries, returned: raisedAll);
            temporaries.Clear();
            Volatile.Write(ref _spareBorrowed, temporaries);
            foreach (var (address, given) in locations ?? [])
            {
                Execution.ObjectReferences.FreeLocation(session, address, given);
            }
        }
    }

    // the event a class declares, and the procedure of a class that handles an event raised by a WithEvents variable, found once: a class defined again has symbols
    // of its own, so what is kept for the old ones is never read. Compiled code finds them here too (CompiledActivation.BeginRaise, CanCallHandler).
    private readonly ConcurrentDictionary<EventKey, VBEventMemberSymbol> _events = new();
    private readonly ConcurrentDictionary<HandlerKey, VBTypeMemberSymbol> _handlers = new();

    internal VBEventMemberSymbol? EventOf(VBClassModuleSymbol type, string eventName)
    {
        var key = new EventKey(type, eventName);
        if (_events.TryGetValue(key, out var kept))
        {
            return kept;
        }

        var found = type.FindEvent(eventName);
        if (found is not null)
        {
            _events[key] = found;
        }

        return found;
    }

    internal VBTypeMemberSymbol? HandlerOf(VBClassModuleSymbol type, VBTypeMemberSymbol variable, VBEventMemberSymbol raised, ISymbolResolver resolver)
    {
        var key = new HandlerKey(type, variable, raised);
        if (_handlers.TryGetValue(key, out var kept))
        {
            return kept;
        }

        var found = ClassModuleEventSemantics.HandlerOf(type, variable, raised, resolver);
        if (found is not null)
        {
            _handlers[key] = found;
        }

        return found;
    }

    private readonly record struct EventKey(VBClassModuleSymbol Type, string Name) : IEquatable<EventKey>
    {
        public bool Equals(EventKey other) => ReferenceEquals(Type, other.Type) && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Type), StringComparer.OrdinalIgnoreCase.GetHashCode(Name));
    }

    private readonly record struct HandlerKey(VBClassModuleSymbol Type, VBTypeMemberSymbol Variable, VBEventMemberSymbol Raised) : IEquatable<HandlerKey>
    {
        public bool Equals(HandlerKey other) => ReferenceEquals(Type, other.Type) && ReferenceEquals(Variable, other.Variable) && ReferenceEquals(Raised, other.Raised);

        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Type), RuntimeHelpers.GetHashCode(Variable), RuntimeHelpers.GetHashCode(Raised));
    }
    /// <summary>
    /// Binds the arguments written at a call site to <paramref name="parameters"/> (<strong>MS-VBAL §5.3.1.11</strong>):
    /// each is evaluated, a <c>ByRef</c> one that names a variable is aliased to it, and any other is Let-coerced to the
    /// parameter's declared type.
    /// </summary>
    /// <param name="session">The session the arguments are evaluated against.</param>
    /// <param name="context">The scope the arguments are written in.</param>
    /// <param name="parameters">The parameters of whatever is called, without its <c>Me</c>.</param>
    /// <param name="argumentNodes">The arguments, as written.</param>
    /// <param name="arguments">What the call is made with, one per parameter. Empty when binding failed.</param>
    /// <param name="isKnown">
    /// Whether every argument the binding evaluated is known. A variable passed by reference, and the elements of a <c>ParamArray</c>, are not
    /// judged here: they are passed as storage that keeps whether what it holds is known (<see cref="IKnowledgeBinding"/>).
    /// </param>
    /// <param name="external">
    /// Whether what is called is a <c>Declare</c>d procedure, whose arguments are passed the way a native library takes them: a <c>ByVal String</c> is the
    /// buffer of the variable it names, which the library may write to and which takes what it wrote, and an <c>As Any</c> parameter takes a variable of any
    /// type by reference.
    /// </param>
    /// <param name="borrowed">
    /// Where the addresses an element of an array passed by reference is given are added: the caller gives them back (<see cref="GiveBack"/>) once the call
    /// made with the arguments is over, which is as long as the elements are passed as variables.
    /// </param>
    /// <param name="boundArguments">
    /// How each argument is passed, bound with the call (<see cref="BoundArgument"/>), one for each of <paramref name="parameters"/>: what is mapped once, and
    /// an argument that is no variable is not tried as one. <see langword="null"/> maps <paramref name="argumentNodes"/> here.
    /// </param>
    /// <param name="reachedThrough">
    /// For a member of an object, the expression the object was reached through: when it is declared <c>Object</c> or <c>Variant</c>, whatever its object
    /// is, the call is MS-VBA's late-bound one, through the object's <c>IDispatch</c>: a value other than an object given to a parameter of a class or
    /// <c>Object</c> is a type mismatch (<see cref="IsLateBound"/>), and so is a <c>Null</c> given to a parameter that takes none (<see cref="AsDispatched"/>).
    /// </param>
    /// <param name="called">With <paramref name="reachedThrough"/>, the member that is called (<see cref="GivesNothing"/>).</param>
    /// <param name="indexedThrough">
    /// For the index arguments of a <c>Property Let</c> or <c>Property Set</c> of an object, the expression the object was reached through: what says
    /// whether they are given as to a call bound late.
    /// </param>
    /// <param name="raisedOn">
    /// For the arguments of a <c>RaiseEvent</c>, the object it raises the event on: they are evaluated left to right (<see cref="ArgumentOrder.LeftToRight"/>).
    /// </param>
    /// <returns>The error that stopped the binding, or <see langword="null"/> when every argument was bound.</returns>
    private RuntimeSemanticsEvaluationResult? BindArguments(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<VBParameterSymbol> parameters,
        ImmutableArray<ExpressionNode> argumentNodes, out IRuntimeValue[] arguments, out bool isKnown, List<MemoryAddress> borrowed, bool external = false,
        bool cellReferences = false, ImmutableArray<BoundArgument>? boundArguments = null, bool anyByAddress = false,
        ExpressionNode? reachedThrough = null, VBTypeMemberSymbol? called = null, ExpressionNode? indexedThrough = null, VBRuntimeObjectId? raisedOn = null)
    {
        arguments = [];
        isKnown = true;
        if (LetCoercionProvider is null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var given = boundArguments ?? default;
        var mapResult = given.IsDefault ? MappedArguments(parameters, argumentNodes) : null;
        if (mapResult?.Error is { } mappingError)
        {
            return mappingError;
        }

        // a procedure with no parameter is given the one empty list, which has no element to write.
        IRuntimeValue[] bound = parameters.IsEmpty ? [] : new IRuntimeValue[parameters.Length];
        var order = OrderOf(session, context, parameters, given, mapResult, reachedThrough, raisesEvent: raisedOn is not null);
        var calls = ArgumentCalls.Begin(session);
        try
        {
            if (BindArgumentsInOrder(session, context, parameters, order, given, mapResult, bound, calls, ref isKnown, borrowed, external, cellReferences,
                    anyByAddress, reachedThrough, called, takenThrough: reachedThrough ?? indexedThrough, raisedOn) is { } error)
            {
                return error;
            }

            calls.Settle();
        }
        finally
        {
            calls.End();
        }

        arguments = bound;
        return null;
    }

    // the arguments evaluated and bound in the order MS-VBA evaluates them (ArgumentOrder): the calls among them first, left to right - those inside an
    // argument that is no call made ahead of the rest of it, and known until the call is bound - then the others, right to left.
    // Those of a RaiseEvent are each evaluated whole, left to right (ArgumentOrder.LeftToRight).
    private RuntimeSemanticsEvaluationResult? BindArgumentsInOrder(IRuntimeSession session, RuntimeEvaluationContext context,
        ImmutableArray<VBParameterSymbol> parameters, ArgumentOrder order, ImmutableArray<BoundArgument> given, ArgumentMapResult? mapResult,
        IRuntimeValue[] bound, ArgumentCalls calls, ref bool isKnown, List<MemoryAddress> borrowed, bool external, bool cellReferences, bool anyByAddress,
        ExpressionNode? reachedThrough, VBTypeMemberSymbol? called, ExpressionNode? takenThrough, VBRuntimeObjectId? raisedOn)
    {
        var mapped = mapResult?.Mapped;
        foreach (var step in order)
        {
            var i = step.Index;
            calls.Open(i);
            if (step.CallsOnly)
            {
                if (calls.CanHoist
                    && calls.KnowCallsIn(this, session, context, given.IsDefault ? null : given[i], given.IsDefault ? mapped![i] : null) is { } failed)
                {
                    return failed;
                }

                continue;
            }

            var parameter = parameters[i];
            var boundArgument = given.IsDefault ? null : given[i];

            // an object in parentheses is given to the parameter as MS-VBA gives it (EvaluateArgument); a Declare's is what the parentheses evaluate to.
            var givenTo = external ? null : parameter;

            if (parameter is ParamArrayParameterSymbol)
            {
                var collected = boundArgument is null
                    ? CollectParamArrayArguments(session, context, parameter, givenTo, called, borrowed, mapResult!.ParamArrayArguments)
                    : CollectParamArrayArguments(session, context, parameter, givenTo, called, borrowed, default, boundArgument.Elements);
                if (collected.Error is { } collectError)
                {
                    return collectError;
                }

                bound[i] = collected.Value!;
                continue;
            }

            var argumentNode = boundArgument is null ? mapped![i] : boundArgument.Expression;

            if (argumentNode is null or MissingArgumentNode)
            {
                // Unmapped, always Optional here (MapArguments already errored otherwise) - no caller
                // expression to Let-coerce or alias, so the value an omitted argument gives the parameter.
                var omitted = OmittedArgument(session, parameter);
                if (!omitted.IsSuccess)
                {
                    return omitted;
                }

                // a Declare's ByRef parameter is given the address of the value an omitted argument gives it, as of any value written without ByVal.
                if (external && RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind))
                {
                    if (InTemporary(session, argumentNode?.SourceLocation ?? default, omitted.Result!, out bound[i]) is { } omittedError)
                    {
                        return omittedError;
                    }

                    continue;
                }

                bound[i] = omitted.Result!.RuntimeValue;
                continue;
            }

            // an argument bound as no variable is not tried as one - but by a library that takes what it is given, which passes a value by reference too.
            // a variable declared As New that holds no object yet is made by a read of it, which a library that only reads it (ReadsByReference) makes too.
            var aliased = BoundArgument.IsGivenVariable(parameter) && (external || boundArgument is not { Passing: ArgumentPassing.Value })
                && !(parameter.GetProperty(StdLibSymbolProperties.ReadsByReference) && boundArgument is { Value: BoundVariable { IsAutoInstantiated: true } })
                || external && parameter.ResolvedType is VBStringType
                || anyByAddress && parameter.GetProperty(SymbolProperties.PassedByAddress) && argumentNode is not ByValArgumentExpressionNode;
            var value = boundArgument?.Value;
            RuntimeSemanticsEvaluationResult? evaluatedInstead = null;

            // an object variable given to a parameter of another class or of Object is passed as a variable of the parameter's own, which the variable is Set to
            // when the call has returned (ObjectArgument).
            if (aliased && !external && !anyByAddress && parameter.ResolvedType is VBClassType or VBObjectType
                && RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                && TryPassObject(session, context, argumentNode, value, parameter, borrowed, out var objectReference, out evaluatedInstead))
            {
                bound[i] = objectReference;
                continue;
            }

            // the variable a Declare gives back what its function wrote in a String is looked for inside the parentheses around it (RD-VBAL §5.2.3.5).
            var variableNode = external && DeclareStringArgument.IsGivenBack(parameter) ? argumentNode.WithoutParentheses() : argumentNode;

            // a variable held in a cell of the caller's activation is passed as the cell, which the parameter's slot holds too - to a
            // procedure the workspace's invoker runs, which is what reads a cell reference: a library, a server and the handlers of an event are given
            // an address.
            if (aliased && evaluatedInstead is null && cellReferences && TryReferenceCell(session, argumentNode, parameter, context, out var cellReference))
            {
                bound[i] = cellReference;
                continue;
            }

            if (aliased && evaluatedInstead is null && TryResolveByRefArgument(session, context, variableNode, parameter, borrowed, out var reference,
                    out evaluatedInstead, external, anyByAddress))
            {
                bound[i] = reference;

                // a parameter the library only reads (ReadsByReference) is given the variable to be told what it is declared as: what it holds is an argument
                // of the call as a value is, assumed in an analysis and not known when the variable's cell is not.
                if (parameter.GetProperty(StdLibSymbolProperties.ReadsByReference))
                {
                    if (AssumesVariables)
                    {
                        Observation?.Assume();
                    }

                    isKnown &= !AssumesVariables && !(reference is VBRuntimeReference read
                        && session.Symbols.Resolver.TryRead(read, parameter.ResolvedType, out var held) && held is IKnowledgeBinding { IsKnown: false });
                }

                continue;
            }

            // a fixed-length String given to a String reference parameter, or to a Declare's String parameter, is passed as a String of its own, which the
            // variable is let to when the call is over (FixedStringArgument).
            if (aliased && evaluatedInstead is null && (external || !anyByAddress && RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind))
                && parameter.ResolvedType is VBStringType and not VBFixedStringType
                && TryPassFixedString(session, context, variableNode, borrowed, out var fixedString, out evaluatedInstead))
            {
                bound[i] = fixedString;
                continue;
            }

            // a fixed-length String variable given by value is let the text that was read when the call is over, as one given by reference is let what the
            // parameter holds: over what the procedure assigned the variable (MS-VBA, observed in Excel for a variable, an element and a field). MS-VBA looks
            // through parentheses around it (observed in Excel for a variable, and for an element given to a Declare), which make a copy for a ByRef parameter.
            var isWrittenBack = !external && !anyByAddress && IsUnobserved && parameter.ResolvedType is VBStringType and not VBFixedStringType
                && !RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                && argumentNode.WithoutParentheses() is (SimpleNameExpressionNode or IndexExpressionNode or MemberAccessExpressionNode) and var place
                && PlaceTypeOf(session, context, value is not null && ReferenceEquals(place, argumentNode) ? value : BoundTreeOf(session, place, context))
                    is VBFixedStringType;

            // a scalar passed by value, evaluated on payloads and let-coerced to the parameter's type exactly, is passed as that.
            if (!aliased && !external && !isWrittenBack
                && TryEvaluateArgumentUnboxed(session, argumentNode, value, parameter.ResolvedType, context, out var payloadArgument,
                    value is null ? takenThrough : null))
            {
                bound[i] = payloadArgument;
                continue;
            }

            // an argument is evaluated once: what binding it by reference already evaluated is what is passed, and not evaluated again. A Single, Double or
            // Date expression is converted to the parameter's type from the extended format it is computed in (MS-VBAL §5.6.9.3).
            var argumentResult = evaluatedInstead
                ?? (value is null ? EvaluateUnboundArgument(session, argumentNode, parameter.ResolvedType, context, takenThrough, givenTo)
                    : IsWide(value) ? EvaluateLetCoercedTo(session, value, parameter.ResolvedType, context)
                    : IsInParentheses(value) ? EvaluateArgument(session, value, context, givenTo)
                    : EvaluateBoundArgument(session, value, context));
            if (argumentResult is { } evaluated && !evaluated.IsSuccess)
            {
                // what an argument raises is the call's error, with no value of its own for the call to have returned.
                return Unvalued(evaluated);
            }
            if (argumentResult is null)
            {
                return RuntimeSemanticsEvaluationResult.InternalError();
            }

            calls.Gives(argumentResult.Value.Result);

            if (isWrittenBack && argumentResult.Value.Result is { IsIndeterminate: false, RuntimeValue.BoxedValue: string text }
                && session.Storage.TryAllocate(VBStringType.TypeInfo.DefaultValue.Size,
                    new Execution.FixedStringArgument(null, 0, argumentNode.WithoutParentheses(), text), out var writtenBack))
            {
                borrowed.Add(writtenBack);
            }

            // what is passed is a value, which keeps nothing of whether it is known: the call is told here.
            isKnown &= !argumentResult.Value.Result!.IsIndeterminate;
            if (BindValue(session, context, parameter, argumentNode, argumentResult.Value.Result!, external, anyByAddress, reachedThrough, takenThrough,
                called, out bound[i]) is { } bindingError)
            {
                return bindingError;
            }

            // no handler of an event is given an object that ended. A handler holds the object of a ByVal parameter while it runs, and nothing more is needed
            // for one handler: the statement holds it when an argument evaluated after it runs code, or a handler before the last could let go of every other
            // reference to it, and holds the object of a ByRef parameter given a value, which no handler holds.
            if (raisedOn is { } source && ObjectReferences.CanHoldAnObject(parameter.ResolvedType)
                && (i < mapResult?.LastToRunCode || RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind)
                    || session.Objects.EventSubscribers(source).Count > 1))
            {
                ObjectReferences.HoldTemporarily(session, bound[i]);
            }
        }

        return null;
    }

    /// <summary>
    /// What a parameter passed by value is given of <paramref name="value"/>, which its argument evaluated to (MS-VBAL §5.3.1.11), as a call the interpreter
    /// makes gives it: what compiled code gives a <c>Variant</c> parameter of a function of the standard library, of what a call of the workspace returned.
    /// </summary>
    /// <param name="session">The session the call is made in.</param>
    /// <param name="context">The scope the argument is written in.</param>
    /// <param name="parameter">The parameter.</param>
    /// <param name="argumentNode">The argument, as written, where an error coercing it is raised.</param>
    /// <param name="value">What the argument evaluated to.</param>
    /// <param name="bound">What the parameter is given.</param>
    /// <returns>The error giving it raised, or <see langword="null"/> when it was given.</returns>
    internal RuntimeSemanticsEvaluationResult? BindArgumentValue(IRuntimeSession session, RuntimeEvaluationContext context, VBParameterSymbol parameter,
        ExpressionNode argumentNode, VBTypedValue value, out IRuntimeValue bound)
    {
        bound = null!;
        return LetCoercionProvider is null ? RuntimeSemanticsEvaluationResult.InternalError()
            : BindValue(session, context, parameter, argumentNode, value, external: false, anyByAddress: false, reachedThrough: null, takenThrough: null,
                called: null, out bound);
    }

    // the parameter given the value its argument evaluated to, for BindArguments: held in a Variant, Set-coerced, or let-coerced to the parameter's type.
    private RuntimeSemanticsEvaluationResult? BindValue(IRuntimeSession session, RuntimeEvaluationContext context, VBParameterSymbol parameter,
        ExpressionNode argumentNode, VBTypedValue value, bool external, bool anyByAddress, ExpressionNode? reachedThrough, ExpressionNode? takenThrough,
        VBTypeMemberSymbol? called, out IRuntimeValue bound)
    {
        bound = null!;

        // a scalar or a String a call returned, passed to a Variant: the Variant holds it as it is, of its own type (MS-VBAL §5.5.1.2.12).
        if (!external && parameter.ResolvedType is VBVariantType && TryHoldInVariant(value, out var held))
        {
            bound = held;
            return null;
        }

        // an object passed to a parameter declared as a class or as Object is Set-assigned to the parameter's new
        // local (MS-VBAL §5.3.1.11): the parameter holds the reference, and nothing asks the object for a value. So is
        // one passed to a Variant, which holds the object itself: "if the value type of the argument is a specific class
        // or Nothing, its data value is Set-assigned" to the local - not what the object's default member returns. That is
        // the argument's value type, which is the object's class whether the object is held by an object variable or by a Variant.
        // a parameter passed by address (ObjPtr) is given the object where it is, or in a temporary (below).
        if (SetCoercion is { } setCoercion
            && HeldObject(value) is { } passedObject
            && parameter.ResolvedType is VBClassType or VBObjectType or VBVariantType
            && !(anyByAddress && parameter.GetProperty(SymbolProperties.PassedByAddress)))
        {
            var setResult = setCoercion.EvaluateSetCoercion(session, argumentNode, passedObject, parameter.ResolvedType);
            if (!setResult.IsSuccess)
            {
                return setResult;
            }

            bound = setResult.Result!.RuntimeValue;
            return null;
        }

        // `As Any` has no type to coerce to: the argument is passed as what it is.
        if (external && parameter.ResolvedType is VBUnknownType)
        {
            return PassToDeclare(session, parameter, argumentNode, value, out bound);
        }

        // a library member's `As Any` is given an address (VarPtr): what is no variable is passed in a temporary of the statement, which has one until
        // the statement is over (MS-VBA: VarPtr(1) is not 0, and two of one statement differ - ArgumentTemporary).
        var typedByAddress = anyByAddress && parameter.GetProperty(SymbolProperties.PassedByAddress);
        if (anyByAddress && parameter.ResolvedType is VBUnknownType || typedByAddress)
        {
            var passed = value;

            // `ByVal` passes the bytes the value is stored in where an address goes (StdLibAsAnyAttribute): VarPtr(ByVal 1234) is 1234.
            if (!typedByAddress && argumentNode is ByValArgumentExpressionNode && PassedByValAsAny(passed) is { } pointer)
            {
                bound = new VBRuntimeValue<long>(pointer);
                return null;
            }

            // a parameter of a type of its own is given a temporary of that type: StrPtr(5) is the address of the characters of "5"
            // (StdLibByAddressAttribute).
            // An object is one as it is: ObjPtr(New Thing) is the address of the new object's interface.
            if (typedByAddress && !(parameter.ResolvedType is VBObjectType && HeldObject(passed) is not null))
            {
                var temporaryFrame = new LetCoercionStackFrame(argumentNode.Identity, InputIndex.CoercionSourceValue,
                    passed, new VBTypeDescValue(parameter.ResolvedType), ConversionSite.Argument);
                var coerced = LetCoercionProvider!.EvaluateLetCoercionSemantics(session.Symbols.Resolver, argumentNode, temporaryFrame);
                if (!coerced.IsSuccess)
                {
                    return coerced.IsApplicable ? RuntimeSemanticsEvaluationResult.Error(coerced.ErrorInfo!) : RuntimeSemanticsEvaluationResult.InternalError();
                }

                passed = coerced.Result!;
            }

            return InTemporary(session, argumentNode.SourceLocation, passed, out bound);
        }

        if (GivesNothing(session, context, parameter, value, reachedThrough, called) && !DenotesAVariable(session, context, argumentNode))
        {
            bound = VBObjectValue.Nothing.RuntimeValue;
            return null;
        }

        // ByVal parameter passing Let-coerces the argument to the parameter's own declared type
        // (MS-VBAL §5.5.1.2) before it's ever wrapped into a fresh binding - the same rule any other
        // Let-target follows, a literal "5" (Integer) passed to a Long parameter included. A ByRef
        // parameter whose argument wasn't recognized as an aliasable variable above falls through to
        // this exact same path (MS-VBAL §5.3.1.11's own "otherwise" case) - a fresh local, never a
        // reported error.
        // by its plan when it can be: a number, a Boolean, a date or a String let-coerced to a parameter of a type a plan converts to.
        if (TryConvertUnobserved(value, parameter.ResolvedType, out var planned))
        {
            return external ? PassToDeclare(session, parameter, argumentNode, planned, out bound) : Bound(planned, out bound);
        }

        var taken = external ? parameter.ResolvedType : ArrayTakenAs(parameter.ResolvedType, value);
        var coercionFrame = new LetCoercionStackFrame(argumentNode.Identity, InputIndex.CoercionSourceValue,
            value, new VBTypeDescValue(taken), ConversionSite.Argument);
        var coercionResult = LetCoercionProvider!.EvaluateLetCoercionSemantics(session.Symbols.Resolver, argumentNode, coercionFrame);
        if (!coercionResult.IsApplicable)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }
        if (!coercionResult.IsSuccess)
        {
            // reached late bound, a value other than an object given to a parameter of a class or Object is a type mismatch, as the IDispatch the call
            // goes through makes it, and not error 424; the member is not entered (observed in VB6: a class's method and PaintPicture's picture). So is an
            // object with no default member given to a parameter of another type, and not error 438 (observed in Excel, of a member of the workspace's: a
            // library's is not measured, and keeps 438).
            var error = coercionResult.ErrorInfo!;
            return RuntimeSemanticsEvaluationResult.Error(
                error.ErrorId == (int)VBRuntimeErrorId.ObjectRequired && parameter.ResolvedType is VBObjectType or VBClassType
                    && HeldObject(value) is null && IsLateBound(session, context, reachedThrough)
                    ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, error.Location, error.Verbose)
                : error.ErrorId == (int)VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod && HeldObject(value) is not null
                    && called is not null && !RuntimeCallableBindingFactory.IsLibraryMember(called) && IsLateBound(session, context, reachedThrough)
                    ? VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, error.Location, error.Verbose)
                    : AsDispatched(session, context, takenThrough, error));
        }

        // an array coerced to an array parameter is a fresh copy nothing has bound yet, so it has no
        // RuntimeValue of its own to hand over: it is boxed around itself instead, the same shape
        // SymbolAddressTable.FreshBinding gives an array variable and a ParamArray is collected into. A
        // standard-library array parameter always arrives here, being ByVal; a ByRef one does when its
        // argument is not a variable it can alias - an array of another element type (IsOfDeclaredType).
        // a record that is no variable - what a function or a property returns - is passed by reference as a copy, in a temporary of the statement: it is no
        // value with a binding of its own to hand over. (A field of a record held by a variable is one: TryResolveRecordFieldByRefArgument.)
        if (coercionResult.Result is VBUserDefinedTypeValue record && RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind))
        {
            if (!session.Storage.TryAllocate(record.Size, SymbolAddressTable.FreshBinding(record), out var copy))
            {
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfMemory, argumentNode.SourceLocation,
                    Exceptions.VBProcedureCall_OutOfMemory_Temporary_Verbose));
            }

            session.Objects.PushTemporary(new ArgumentTemporary(copy));
            bound = new VBRuntimeReference(copy, record.TypeInfo);
            return null;
        }

        if (coercionResult.Result is VBArrayValue array)
        {
            bound = new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(array));
            return null;
        }

        return external ? PassToDeclare(session, parameter, argumentNode, coercionResult.Result!, out bound) : Bound(coercionResult.Result!, out bound);

        static RuntimeSemanticsEvaluationResult? Bound(VBTypedValue given, out IRuntimeValue bound)
        {
            bound = given.RuntimeValue;
            return null;
        }
    }

    // what a Declare's parameter is given of a value: a ByRef parameter, As Any too, is given a value written without ByVal at the address of a temporary
    // of the statement, as MS-VBA passes one (the fresh local of MS-VBAL §5.3.1.11), and what the function leaves there goes nowhere. A value written ByVal,
    // and any value of a ByVal parameter, is passed as itself: DeclaredProcedureProvider passes a value that names no place by value, a number as the
    // number and a String as the address of an ANSI copy of it - `CopyMemory L, ByVal "abcd", 4` copies the characters, not an address.
    private static RuntimeSemanticsEvaluationResult? PassToDeclare(
        IRuntimeSession session, VBParameterSymbol parameter, ExpressionNode argumentNode, VBTypedValue value, out IRuntimeValue bound)
    {
        if (argumentNode is ByValArgumentExpressionNode || !RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind))
        {
            // As Any has only what it is given to say what that is: a value whose runtime value does not say its type (an error's is a number) is given in a
            // Variant, which does.
            bound = parameter.ResolvedType is VBUnknownType
                && value is VBEmptyValue or VBNullValue or VBErrorValue or VBDecimalValue or VBArrayValue or VBUserDefinedTypeValue
                    ? new VBVariantValue(value).RuntimeValue
                    : value.RuntimeValue;
            return null;
        }

        return InTemporary(session, argumentNode.SourceLocation, value, out bound);
    }

    // a value passed by reference in a temporary of the statement, which holds it until the statement is over (ArgumentTemporary).
    private static RuntimeSemanticsEvaluationResult? InTemporary(IRuntimeSession session, SourceLocation site, VBTypedValue value, out IRuntimeValue bound)
    {
        bound = null!;
        if (!session.Storage.TryAllocate(value.Size, SymbolAddressTable.FreshBinding(value), out var temporary))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfMemory, site,
                Exceptions.VBProcedureCall_OutOfMemory_Temporary_Verbose));
        }

        HoldsPointer(session, temporary, value.TypeInfo);
        session.Objects.PushTemporary(new ArgumentTemporary(temporary));
        bound = new VBRuntimeReference(temporary, value.TypeInfo);
        return null;
    }

    private readonly record struct ParamArrayCollectResult(IRuntimeValue? Value, RuntimeSemanticsEvaluationResult? Error);

    // MS-VBAL §5.3.1.11: the trailing extra positional arguments become a fresh, 0-based Variant array bound to the ParamArray parameter. Boxed as
    // VBRuntimeArrayValue (matching SymbolAddressTable.FreshBinding's own shape for an array value) so VBArrayType.CreateValue can unbox it correctly once
    // RuntimeProcedureInvoker pushes it onto the callee's frame.
    // MS-VBAL §5.3.1.5: the param array "behaves as if it was an array whose elements were 'byref' <positional-param> elements whose declared types were
    // Variant": an argument that is a variable is passed by reference, and its element is the variable - its own cell for a Variant, and a Variant that
    // refers to it for a variable of another type (VariantReferenceBindingHandle), which what is assigned to the element is coerced to (MS-VBA, observed
    // in Excel). Any other argument - a value, an expression, a variable in parentheses - is a copy, Let-coerced to Variant.
    // A variable declared as a class (not As Object) and a fixed-length String are read where the argument is written, and not once a later argument that
    // calls something has replaced what they hold (MS-VBA, observed in Excel): the element keeps what the variable held (KeptArgument). A member of a class
    // is given the variable as the later argument left it, and so is CallByName.
    // elementNodes: the arguments collected, bound with the call, in place of argumentNodes. givenTo: what an object in parentheses is given to
    // (EvaluateArgument), the parameter or none. called: the procedure, when it is known.
    private ParamArrayCollectResult CollectParamArrayArguments(
        IRuntimeSession session, RuntimeEvaluationContext context, VBParameterSymbol parameter, VBParameterSymbol? givenTo, VBTypeMemberSymbol? called,
        List<MemoryAddress> borrowed, ImmutableArray<ExpressionNode> argumentNodes, ImmutableArray<BoundNode> elementNodes = default)
    {
        var count = elementNodes.IsDefault ? argumentNodes.Length : elementNodes.Length;
        var keepsWhatVariablesHold = IsUnobserved && called is not null && !StdLib.StdLibDispatcher.HasReceiver(called)
            && !parameter.GetProperty(SymbolProperties.TypeLibraryByRef);
        int? lastToRunCode = null;

        // a ParamArray that collects nothing is still an array of one dimension, with no elements: UBound of it is -1 (whatever Option Base says,
        // it is 0-based), and IsMissing of it is True, as MS-VBA has it.
        var array = Execution.RuntimeProcedureInvoker.NewParamArray(count);
        for (var i = 0; i < count; i++)
        {
            var argumentNode = elementNodes.IsDefault ? argumentNodes[i] : elementNodes[i].Expression;

            // an omitted argument is an element that is missing, as an omitted Optional Variant is (MS-VBA, observed in Excel).
            if (argumentNode is MissingArgumentNode)
            {
                array.TrySetElement(BindingKnowledge.NewCell(new VBVariantValue(VBMissingValue.Missing)), i);
                continue;
            }

            RuntimeSemanticsEvaluationResult? evaluatedInstead = null;
            if (TryReferenceVariable(session, context, argumentNode, elementNodes.IsDefault ? null : elementNodes[i], parameter, borrowed, out var variable,
                    out evaluatedInstead))
            {
                if (keepsWhatVariablesHold
                    && variable is VariantReferenceBindingHandle { DeclaredType: VBClassType or VBFixedStringType, Variable: IKnowledgeBinding held } reference
                    && i < (lastToRunCode ??= LastElementToRunCode(session, context, argumentNodes, elementNodes)))
                {
                    // the later call can let go of every other reference to the object: the statement holds it.
                    if (reference.DeclaredType is VBClassType)
                    {
                        ObjectReferences.HoldTemporarily(session, held.Value);
                    }

                    variable = reference with { Variable = new KeptArgument(held) };
                }

                array.TrySetElement(variable, i);
                continue;
            }

            // an element whose subscripts were evaluated in trying it as a variable is what they selected: they are not evaluated again.
            var argumentResult = evaluatedInstead
                ?? (elementNodes.IsDefault
                        ? IsWrittenInParentheses(argumentNode)
                            ? EvaluateArgument(session, BoundTreeOf(session, WrittenValueOf(argumentNode), context), context, givenTo)
                            : EvaluateIndexArgument(session, argumentNode, context)
                    : IsInParentheses(elementNodes[i]) ? EvaluateArgument(session, elementNodes[i], context, givenTo)
                    : EvaluateBoundArgument(session, elementNodes[i], context));
            if (argumentResult is { } evaluated && !evaluated.IsSuccess)
            {
                return new ParamArrayCollectResult(null, evaluated);
            }
            if (argumentResult is null)
            {
                return new ParamArrayCollectResult(null, RuntimeSemanticsEvaluationResult.InternalError());
            }

            // an object is Set-assigned to the Variant it is collected into, as it is to a Variant parameter of its own (MS-VBAL §5.3.1.11): the element holds the
            // object, and nothing asks it for a default value it may not have - which is what CallByName(obj, "Prop", VbSet, other) passes. So is an object a
            // Variant holds, which is what a late-bound member returns: Excel's Range(Cells(1, 1), Cells(2, 2)) is given two Ranges, not their values.
            if (SetCoercion is { } setCoercion && HeldObject(argumentResult.Value.Result) is { } collectedObject)
            {
                var setResult = setCoercion.EvaluateSetCoercion(session, argumentNode, collectedObject, VBVariantType.TypeInfo);
                if (!setResult.IsSuccess)
                {
                    return new ParamArrayCollectResult(null, setResult);
                }

                array.TrySetElement(CollectedCopy(setResult.Result!), i);
                continue;
            }

            var coercionFrame = new LetCoercionStackFrame(argumentNode.Identity, InputIndex.CoercionSourceValue,
                argumentResult.Value.Result!, new VBTypeDescValue(VBVariantType.TypeInfo), ConversionSite.Argument);
            var coercionResult = LetCoercionProvider!.EvaluateLetCoercionSemantics(session.Symbols.Resolver, argumentNode, coercionFrame);
            if (!coercionResult.IsApplicable)
            {
                return new ParamArrayCollectResult(null, RuntimeSemanticsEvaluationResult.InternalError());
            }
            if (!coercionResult.IsSuccess)
            {
                return new ParamArrayCollectResult(null, RuntimeSemanticsEvaluationResult.Error(coercionResult.ErrorInfo!));
            }

            array.TrySetElement(CollectedCopy(coercionResult.Result!), i);
        }

        return new ParamArrayCollectResult(new VBRuntimeValue<VBRuntimeArrayValue>(new VBRuntimeArrayValue(array)), null);
    }

    // the index of the last element of a param array whose argument makes a call or an object with New, or -1: what BoundArray.LastToRunCode is of the Array
    // keyword's elements.
    private int LastElementToRunCode(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<ExpressionNode> argumentNodes, ImmutableArray<BoundNode> elementNodes)
    {
        var written = elementNodes.IsDefault ? WrittenValues(session, context, argumentNodes) : default;
        for (var index = (elementNodes.IsDefault ? written.Length : elementNodes.Length) - 1; index >= 0; index--)
        {
            var node = elementNodes.IsDefault ? written[index] : elementNodes[index];
            if (node is not null && (ArgumentOrder.ContainsCall(node) || ArgumentOrder.ContainsNew(node)))
            {
                return index;
            }
        }

        return -1;
    }

    // the element a param array collects a copy of an argument in: a Variant's cell, as an element of a Variant array is (ElementCells).
    private static IBindingHandle CollectedCopy(VBTypedValue copy)
        => copy is VBVariantValue variant ? ElementCells.OfVariant(variant) : BindingKnowledge.NewCell(copy);

    // the cell an element of a param array is when its argument is a variable, passed by reference as one is to a ByRef Variant parameter: a Variant that
    // refers to the variable, as the type it is declared. An array is the caller's own, and a fixed-length String is written back (MS-VBA, observed in Excel).
    // A record is given as a copy: MS-VBA refuses one of a project's own at compile time. bound: the argument's node, bound with the call; null binds it here.
    private bool TryReferenceVariable(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument, BoundNode? bound, VBParameterSymbol paramArray,
        List<MemoryAddress> borrowed, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IBindingHandle? cell, out RuntimeSemanticsEvaluationResult? evaluated)
    {
        cell = null;
        evaluated = null;

        // only a name, a member and an element of an array can be a variable: a literal, an operator's result, a parenthesized expression is a copy.
        if (argument is not (SimpleNameExpressionNode or IndexExpressionNode or MemberAccessExpressionNode))
        {
            return false;
        }

        // a variable named by its bare name is bound once, and is read and written through its cell: the cell is what the element refers
        // to, with no address made for it - when nothing is assumed of it. A Variant reference parameter given a variable of another type is not this.
        if (!AssumesVariables && Observation is null && (bound as BoundVariable ?? BoundVariableOf(session, argument, context)) is { } named
            && named.Variable is ITypedSymbol { ResolvedType: var declaredAs } && BindingOf(session, named) is (var variableCell, null)
            && variableCell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            if (declaredAs is VBUserDefinedType)
            {
                return false;
            }

            // a variable declared As New is given an object when it is referred to (MS-VBAL §5.2.3.1.4): the one place it is, a read of it.
            if (named.IsAutoInstantiated && ReadBoundVariable(session, named) is { IsSuccess: false } instantiation)
            {
                evaluated = instantiation;
                return false;
            }

            cell = new VariantReferenceBindingHandle(variableCell, declaredAs);
            return true;
        }

        var element = ByRefVariantOf(paramArray);
        if (!TryResolveByRefArgument(session, context, argument, element, borrowed, out var reference, out evaluated)
            || !session.Symbols.Resolver.TryRead(reference, element.ResolvedType, out var variable))
        {
            return false;
        }

        if (reference.DeclaredType is VBUserDefinedType)
        {
            evaluated = IsUnobserved ? RuntimeSemanticsEvaluationResult.Success(reference.DeclaredType.CreateValue(variable)) : null;
            return false;
        }

        cell = new VariantReferenceBindingHandle(variable, reference.DeclaredType ?? VBVariantType.TypeInfo);
        return true;
    }

    // the ByRef Variant parameter that stands for a parameter where a variable of any type is to be found: what each element of a param array is declared as
    // (MS-VBAL §5.3.1.5), and what an object variable is found through for a parameter of another class (TryPassObject). One for each parameter.
    private static VBParameterSymbol ByRefVariantOf(VBParameterSymbol parameter)
        => ByRefVariants.GetValue(parameter, static declared => new VBParameterSymbol(declared.WorkspaceRoot, declared.ParentUri, declared.Name,
            declared.Range, declared.SelectionRange, ParameterKind.ExplicitByRef, VBVariantType.TypeInfo));

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VBParameterSymbol, VBParameterSymbol> ByRefVariants = [];

    // the param array the Array keyword's arguments are tried as variables for (EvaluateBoundArray): the keyword declares none.
    private static readonly VBParameterSymbol ArrayKeywordArguments = new(new Uri("rdcore://array-keyword/"), new Uri("rdcore://array-keyword/"), "arglist",
        SourceRange.Empty, SourceRange.Empty, ParameterKind.ExplicitByRef, VBVariantType.TypeInfo);

    private sealed class ArgumentMapResult(
        ExpressionNode?[]? mapped, ImmutableArray<ExpressionNode> paramArrayArguments, RuntimeSemanticsEvaluationResult? error)
    {
        public ExpressionNode?[]? Mapped => mapped;

        public ImmutableArray<ExpressionNode> ParamArrayArguments => paramArrayArguments;

        public RuntimeSemanticsEvaluationResult? Error => error;

        // the order the arguments are evaluated in, decided at the first call the map is for (OrderOf).
        public ArgumentOrder? Order { get; set; }

        // of a RaiseEvent, the index of the last argument that runs code (RunsCode), found with the order.
        public int LastToRunCode { get; set; }
    }

    // which argument goes to which parameter is the call site's and the procedure's alone, and is decided once for each: a site is its
    // arguments as written, a procedure its first parameter - the parameters of a member called on an object are the ones after its Me, made again for each
    // call. A site whose arguments are made again for each call is not one to remember: the table stops growing.
    private ArgumentMapResult MappedArguments(ImmutableArray<VBParameterSymbol> parameters, ImmutableArray<ExpressionNode> argumentNodes)
    {
        var key = new ArgumentSite(ImmutableCollectionsMarshal.AsArray(argumentNodes), parameters.IsDefaultOrEmpty ? null : parameters[0], parameters.IsDefault ? 0 : parameters.Length);
        if (_argumentMaps.TryGetValue(key, out var map))
        {
            return map;
        }

        map = MapArguments(parameters, argumentNodes);
        if (Volatile.Read(ref _argumentSites) < MaxArgumentSites && _argumentMaps.TryAdd(key, map))
        {
            Interlocked.Increment(ref _argumentSites);
        }

        return map;
    }

    internal const int MaxArgumentSites = 4096;

    // how many sites are remembered: the table's own Count takes every one of its locks, at each call of a site it does not remember.
    private int _argumentSites;

    // how many call sites the evaluator remembers the mapped arguments of.
    internal int ArgumentSites => Volatile.Read(ref _argumentSites);

    private readonly ConcurrentDictionary<ArgumentSite, ArgumentMapResult> _argumentMaps = new();

    // compared by reference: a symbol is a record, which two procedures' parameters of the same name and type would be equal as.
    private readonly record struct ArgumentSite(ExpressionNode[]? Arguments, VBParameterSymbol? First, int Count)
    {
        public bool Equals(ArgumentSite other)
            => ReferenceEquals(Arguments, other.Arguments) && ReferenceEquals(First, other.First) && Count == other.Count;

        public override int GetHashCode()
            => HashCode.Combine(RuntimeHelpers.GetHashCode(Arguments), RuntimeHelpers.GetHashCode(First), Count);
    }

    /// <summary>
    /// A value that no code wrote, what an interceptor answers a call with, coerced to a declared type as an argument given to a parameter of that type is
    /// (MS-VBAL §5.3.1.11): an object is Set-coerced to a class, <c>Object</c> or <c>Variant</c>, and any other value is Let-coerced.
    /// </summary>
    /// <param name="session">The session the value is given in.</param>
    /// <param name="value">The value.</param>
    /// <param name="type">The type it is coerced to.</param>
    /// <param name="site">Where an error the coercion raises is said to be.</param>
    internal RuntimeSemanticsEvaluationResult CoerceGiven(IRuntimeSession session, VBTypedValue value, VBType type, SourceLocation site)
    {
        if (SetCoercion is { } setCoercion && (type is VBObjectType or VBClassType || type is VBVariantType && HeldObject(value) is not null))
        {
            return setCoercion.EvaluateSetCoercion(session, ValueLetCoercion.Literal(value, site), value, type);
        }

        return LetCoercionProvider is { } letCoercion
            ? ValueLetCoercion.Coerce(letCoercion, session, value, type, site)
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // the object a value is, or a Variant holds - however many Variants deep.
    private static VBObjectValue? HeldObject(VBTypedValue? value) => value switch
    {
        VBObjectValue reference => reference,
        VBVariantValue variant => HeldObject(variant.TypedValue),
        _ => null,
    };

    // MS-VBAL §5.3.1.11 argument mapping (ArgumentMapping.Map), its errors raised as run-time errors: a named argument that names no parameter, the
    // ParamArray or one already given is 448; so is a positional one left out where the parameter is not Optional, which MS-VBAL checks there and not in
    // the sweep for 449 after.
    private static ArgumentMapResult MapArguments(ImmutableArray<VBParameterSymbol> parameters, ImmutableArray<ExpressionNode> argumentNodes)
    {
        var map = ArgumentMapping.Map(parameters, argumentNodes);
        return map.Error switch
        {
            ArgumentMappingError.None => new ArgumentMapResult(map.Mapped, map.ParamArrayArguments, null),
            ArgumentMappingError.NamedArgumentNotFound => Failed(VBRuntimeErrorId.NamedArgumentNotFound, Exceptions.VBNamedArgumentNotFound_UnknownOrDuplicate_Verbose),
            ArgumentMappingError.WrongNumberOfArguments
                => Failed(VBRuntimeErrorId.WrongNumberOfArgumentsOrInvalidPropertyAssignment, Exceptions.VBWrongNumberOfArguments_Verbose),
            ArgumentMappingError.MissingRequiredPositional
                => Failed(VBRuntimeErrorId.NamedArgumentNotFound, Exceptions.VBNamedArgumentNotFound_MissingRequiredPositional_Verbose),
            _ => Failed(VBRuntimeErrorId.ArgumentNotOptional, Exceptions.VBArgumentNotOptional_Verbose),
        };

        ArgumentMapResult Failed(VBRuntimeErrorId error, string verbose)
            => new(null, [], RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(error, map.ErrorAt?.SourceLocation ?? default, verbose)));
    }

    // MS-VBAL §5.3.1.11: a ByRef parameter whose mapped argument's expression is "classified as a
    // variable" gets a real reference-parameter binding instead of a copy - recognized here as
    // a variable whose declared type either is the parameter's own or is given to a Variant (the two shapes the spec
    // gives a reference binding). A variable of another class given to a parameter of a class or Object is bound
    // before this is asked (TryPassObject). Anything else (an expression, a literal, a mismatched-type argument, a
    // read-only target) falls through to the same Let-coerced copy every ByVal argument already gets - MS-VBAL's own
    // "otherwise" case, never an error.
    // evaluated: what the argument is, when finding that it is not such a variable evaluated what it is in or its subscripts, for no caller to evaluate them
    // again: a call in them is made once. An analysis evaluates the argument again, and observes it then.
    private bool TryResolveByRefArgument(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument, VBParameterSymbol parameter, List<MemoryAddress> borrowed,
        out VBRuntimeReference reference, out RuntimeSemanticsEvaluationResult? evaluated, bool external = false, bool anyByAddress = false)
    {
        reference = VBRuntimeReference.NullRef;
        evaluated = null;

        // `f()` is the array itself (MS-VBAL §5.6.13.1), passed by reference as `f` is.
        argument = TheArrayItself(session, context, argument);

        // a call made ahead of the arguments is not a variable, and nothing it is made on is evaluated again.
        if (TryCallMadeAhead(session, context, argument, out evaluated))
        {
            return false;
        }

        // an element of an array is a variable (MS-VBAL §5.6.13.1), passed by reference as one: MS-VBA writes what the callee assigns to the element, and the
        // array is locked for as long as the call runs (ICallStackFrame.LocksArray). A Declare is given the element where it is in the array: the reference
        // says which one, and the marshaller passes the array's data from there. An element of a String array given to a Declare's ByVal String is bound the
        // same way: the function is given a buffer, and the element is what it left there.
        var intoBuffer = external && DeclareStringArgument.IsGivenBack(parameter);
        if (argument is IndexExpressionNode element && (!external || RuntimeProcedureInvoker.IsByRef(parameter.ParameterKind) || intoBuffer))
        {
            return TryResolveElementByRefArgument(session, context, element, parameter, borrowed, out reference, out evaluated, external || anyByAddress,
                atItsAddress: anyByAddress && (parameter.ResolvedType is VBUnknownType || parameter.GetProperty(SymbolProperties.PassedByAddress)),
                stringArrayOnly: intoBuffer);
        }

        // `As Any` is a parameter of a Declare, or of a library member (VarPtr), that takes whatever it is given, a variable of any type by reference - and
        // passes it as the type it is. A library parameter of a type of its own passed by address (StrPtr) takes a variable of its type, which it is given the
        // address of the same way, and a Variant holding a value of it.
        var typedByAddress = anyByAddress && parameter.GetProperty(SymbolProperties.PassedByAddress);
        var takesAny = (external || anyByAddress) && parameter.ResolvedType is VBUnknownType || typedByAddress;
        if (takesAny && argument is SimpleNameExpressionNode anyName
            && session.Symbols.Resolver.ResolveValue(anyName, ScopeKind.Local, context.Scope).Symbol is { } anySymbol and ITypedSymbol anyTyped)
        {
            // a fixed-length String is passed to VarPtr as a String made of it, a temporary of its own (MS-VBA, observed in Excel).
            if (anyByAddress && anyTyped.ResolvedType is VBFixedStringType)
            {
                return false;
            }

            if (typedByAddress && !HoldsValueOf(parameter, anyTyped.ResolvedType, () => Evaluate(session, anyName, context).Result))
            {
                return false;
            }

            // an object variable declared `As New` is given an object when it is used, which passing it to ObjPtr is (MS-VBA, observed in Excel).
            if (typedByAddress && parameter.ResolvedType is VBObjectType && Evaluate(session, anyName, context) is { IsSuccess: false } instantiation)
            {
                evaluated = instantiation;
                return false;
            }

            // the result variable of the function whose code this is has an address of its own (MS-VBA, observed in Excel), which VarPtr and a Declare
            // are given.
            if ((anyByAddress || external) && TryResultVariableAddress(session, context, anySymbol, anyTyped.ResolvedType, out var result))
            {
                HoldsPointer(session, result, anyTyped.ResolvedType);
                reference = new VBRuntimeReference(result, anyTyped.ResolvedType);
                return true;
            }

            // a Variant reference parameter given a variable of another type is a VARIANT of its own that refers to the variable: that is its address. What
            // StrPtr is given of one is the variable it refers to, which holds the String.
            if (anyByAddress && !typedByAddress && session.CallStack.Current is Execution.Frames.CallStackFrame frame
                && frame.TryGetReferenceVariantAddress(anySymbol, session.Environment.Is64Bit ? VariantSize64 : VariantSize32, out var variant))
            {
                reference = new VBRuntimeReference(variant, VBVariantType.TypeInfo);
                return true;
            }

            if (session.Symbols.Resolver.TryGetAddress(anySymbol, out var anyAddress))
            {
                var declaredAs = DeclaredTypeOf(session, anySymbol, anyTyped.ResolvedType);

                // the same Variant given to a Declare is a VARIANT that holds the variable's value: a binding over the variable, at an address of its own for
                // as long as the call runs (borrowed).
                if (external && anyTyped.ResolvedType is VBVariantType
                    && declaredAs is not (VBVariantType or VBArrayType or VBUserDefinedType or VBFixedStringType))
                {
                    if (!session.Symbols.Resolver.TryRead(new VBRuntimeReference(anyAddress, declaredAs), declaredAs, out var referred)
                        || !session.Storage.TryAllocate(VBVariantType.TypeInfo.DefaultValue.Size, new VariantReferenceBindingHandle(referred, declaredAs),
                            out var bound))
                    {
                        return false;
                    }

                    borrowed.Add(bound);
                    reference = new VBRuntimeReference(bound, VBVariantType.TypeInfo);
                    return true;
                }

                HoldsPointer(session, anyAddress, declaredAs);
                reference = new VBRuntimeReference(anyAddress, declaredAs);
                return true;
            }
        }

        // `Module1.Items` is the variable its bare name is, named through its module (MS-VBAL §5.6.12): bound as the name is, not as a member of a value.
        var qualified = argument is MemberAccessExpressionNode qualifiedAccess ? ResolveNamespaceQualified(session, context, qualifiedAccess) : null;
        if (qualified is null && argument is MemberAccessExpressionNode memberAccess)
        {
            // a field of a record is where the record is, at its offset (VarPtr(r.X)). A public variable of an object is a property of its
            // interface to `As Any`, which is given a temporary (MS-VBA: VarPtr(h.Value) is a new address each time, VarPtr(Me.Value) too).
            if (anyByAddress && takesAny)
            {
                return TryResolveRecordFieldAddress(session, context, memberAccess, typedByAddress ? parameter : null, out reference, out evaluated);
            }

            // a public variable of an object named as its member (b.Count, Me.Count, .Count in a With block, late bound too) is passed as a copy, which what
            // the callee assigns is not written back to (MS-VBA, observed in Excel). MS-VBAL §5.6.12 classifies it as a
            // variable, which §5.3.1.11 would pass by reference: RD-VBA does as MS-VBA does, and warns (RDC11026, RD-VBAL §5.3.1.11). Named by itself in its
            // own class it is the variable, bound below as any name is.
            return (!takesAny || external) && TryResolveRecordFieldByRefArgument(session, context, memberAccess, parameter, borrowed, out reference,
                out evaluated, external);
        }

        if (qualified is null && argument is not SimpleNameExpressionNode)
        {
            return false;
        }

        var named = qualified ?? session.Symbols.Resolver.ResolveValue((SimpleNameExpressionNode)argument, ScopeKind.Local, context.Scope).Symbol;
        // a ParamArray is never passed by reference: MS-VBA refuses it as an argument of a ByRef parameter ("Invalid ParamArray use"), and passes it to the
        // library as a value - IsMissing of one that collected nothing is True (recorded in Excel).
        if (named is not { } argumentSymbol || argumentSymbol is ParamArrayParameterSymbol || argumentSymbol is not ITypedSymbol typed
            || (!takesAny && !IsOfDeclaredType(parameter, typed.ResolvedType, external) && parameter.ResolvedType is not VBVariantType)
            || typedByAddress && !HoldsValueOf(parameter, typed.ResolvedType, () => Evaluate(session, argument, context).Result))
        {
            return false;
        }

        // a WithEvents variable is passed as a copy: it keeps its object, and its handlers, whatever the parameter is Set to (MS-VBA, observed in Excel).
        if (!external && !anyByAddress && argumentSymbol.GetProperty(SymbolProperties.WithEvents))
        {
            return false;
        }

        // a ByRef parameter is given the result variable of the function whose code this is at its address (MS-VBAL §5.6.10, §5.3.1.11), as it is given
        // any variable: what the callee or the library writes there is what the function returns.
        if (TryResultVariableAddress(session, context, argumentSymbol, typed.ResolvedType, out var resultAddress))
        {
            reference = new VBRuntimeReference(resultAddress, ReferencedType(parameter, typed.ResolvedType));
            return true;
        }

        if (!session.Symbols.Resolver.TryGetAddress(argumentSymbol, out var address)
            || !session.Symbols.Resolver.GetValue(argumentSymbol).BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            return false;
        }

        // a variable declared As New is given an object when it is referred to (MS-VBAL §5.2.3.1.4): the one place it is, a read of it.
        if (argumentSymbol.GetProperty(SymbolProperties.AutoInstantiated) && Evaluate(session, argument, context) is { IsSuccess: false } notMade)
        {
            evaluated = notMade;
            return false;
        }

        var declared = DeclaredTypeOf(session, argumentSymbol, typed.ResolvedType);

        if (IsReadAsAVariant(parameter, typed.ResolvedType, declared))
        {
            return false;
        }

        if (anyByAddress)
        {
            HoldsPointer(session, address, declared);
        }

        reference = new VBRuntimeReference(address, takesAny ? declared : ReferencedType(parameter, declared));
        return true;
    }

    // the name of a Function or a Property Get, in its own code, is its result variable (MS-VBAL §5.3.1): its address, given the first time it is asked for
    // and the variable's for the rest of the activation (CallStackFrame.TryGetResultAddress).
    private static bool TryResultVariableAddress(IRuntimeSession session, RuntimeEvaluationContext context, Symbol symbol, VBType type, out MemoryAddress address)
    {
        address = default;
        return symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && symbol.Uri.AbsoluteUri == context.Scope.AbsoluteUri
            && session.CallStack.Current is Execution.Frames.CallStackFrame activation
            && activation.TryGetResultAddress(Math.Max(1, VBUserDefinedTypeLayout.WidthOf(type, PointerWidthOf(session))), type, out address);
    }

    // what MS-VBA passes for a value given ByVal to `As Any`: the first bytes it is stored in, read as a whole number (observed in Excel)
    // - a whole number or a Boolean is itself (a Byte unsigned), a Double, a Date or a Currency its 8 bytes, a Variant its VARIANT's type (the
    // word the VARIANT begins with; Empty and Null are Variants). A Single's upper bytes are whatever was there before (MS-VBA gives garbage), and are 0
    // here; a String, an object or any other value has no bytes of the kind, and is passed in a temporary like a value written without ByVal.
    private static long? PassedByValAsAny(VBTypedValue value) => value switch
    {
        VBEmptyValue => (long)VBVarType.VBEmpty,
        VBNullValue => (long)VBVarType.VBNull,
        VBVariantValue { TypedValue: var held } => (long)held.TypeInfo.VarType(),
        VBBooleanValue boolean => boolean.Value.StoredValue != 0 ? -1 : 0,
        VBDoubleValue @double => BitConverter.DoubleToInt64Bits(@double.Value),
        VBDateValue date => BitConverter.DoubleToInt64Bits(((VBRuntimeValue<double>)date.RuntimeValue).StoredValue),
        VBCurrencyValue currency => decimal.ToInt64(currency.Value.Value * 10000m),
        VBSingleValue single => (uint)BitConverter.SingleToInt32Bits(single.Value),
        _ => Conversion.ValueConversions.WholeValueOf(value),
    };

    // the address of a field of a record (VarPtr(r.X)): the record's, plus the field's offset in MS-VBA's layout for the session's pointer width.
    // A fixed-length String field is passed as a String made of it, a temporary, and what is no record's field is too.
    // typed: the parameter, when it is of a type of its own (StrPtr), which a field that holds no value of it is not given to (HoldsValueOf).
    private bool TryResolveRecordFieldAddress(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access, VBParameterSymbol? typed, out VBRuntimeReference reference,
        out RuntimeSemanticsEvaluationResult? evaluated)
    {
        reference = VBRuntimeReference.NullRef;
        evaluated = null;
        if (access.Owner is not { } owner)
        {
            return false;
        }

        if (!TryAddressOfRecord(session, context, owner, out var start, out var record, out var failed, out var ownerResult, out _))
        {
            evaluated = failed ?? MemberOfEvaluated(session, context, access, ownerResult);
            return false;
        }

        var fields = VBUserDefinedTypeLayout.Of(record, PointerWidthOf(session)).Fields;
        var index = FieldIndexOf(fields, access.Member.IdentifierName);
        var inRecord = RuntimeSemanticsEvaluationResult.Success(record);
        if (index < 0 || fields[index].Symbol.ResolvedType is not { } type || type is VBFixedStringType
            || typed is not null && !HoldsValueOf(typed, type,
                () => (MemberOfEvaluated(session, context, access, inRecord) ?? Evaluate(session, access, context)).Result))
        {
            evaluated = MemberOfEvaluated(session, context, access, inRecord);
            return false;
        }

        reference = new VBRuntimeReference(new MemoryAddress(start.Value + fields[index].Offset), type);
        return true;
    }

    // what `owner.name` is, its owner evaluated already; null for an analysis, which evaluates it whole.
    private RuntimeSemanticsEvaluationResult? MemberOfEvaluated(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access, RuntimeSemanticsEvaluationResult? owner)
    {
        if (owner is not { } evaluated || !IsUnobserved)
        {
            return null;
        }

        return !evaluated.IsSuccess ? evaluated
            : BoundTreeOf(session, access, context) is not BoundMember member ? EvaluateMemberOf(session, context, access, null, evaluated.Result!)
            : member.IsLateBound ? AsVariant(EvaluateBoundMemberOf(session, member, context, owner: evaluated))
            : EvaluateBoundMemberOf(session, member, context, owner: evaluated);
    }

    // what an index expression is, what it indexes evaluated already; null where its subscripts come first - subscripts that can run code, when they index a
    // variable declared as an array or what they index is an error - and for an analysis: it is evaluated whole.
    private RuntimeSemanticsEvaluationResult? ElementOfEvaluated(
        IRuntimeSession session, RuntimeEvaluationContext context, IndexExpressionNode element, RuntimeSemanticsEvaluationResult? indexed)
        => indexed is { } callee && IsUnobserved && !MayResizeTheArray(session, context, element.Callee, element.Arguments, default)
            && (callee.IsSuccess || RunNoCode(session, element.Arguments, context))
                ? IndexValue(session, context, element, element, callee)
                : null;

    // a call made ahead of the arguments of the call being bound (ArgumentCalls): what it returned, for nothing it is made on to be evaluated again.
    private bool TryCallMadeAhead(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression,
        out RuntimeSemanticsEvaluationResult? returned)
    {
        returned = KnownOperands.AnyHeld && expression is not SimpleNameExpressionNode && BoundTreeOf(session, expression, context) is var node
            && ArgumentOrder.IsCall(node) && IsKnown(session, node) ? EvaluateBoundNode(session, node, context) : null;
        return returned is not null;
    }

    private static int FieldIndexOf(IReadOnlyList<VBUserDefinedTypeField> fields, string name)
    {
        for (var index = 0; index < fields.Count; index++)
        {
            if (string.Equals(fields[index].Symbol.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    // where a record is in the session's memory, and the record: a variable of a user-defined type, an element of an array of one, or a field of a record
    // that is one itself. lend: an element is lent to the call a place in it is passed to, as an element passed itself is (borrowed). block: the block
    // the record is in (EvaluatePlace). failed: the error of the subscripts of such an element, which is the argument's. itself: what the expression is, a
    // value or an error, when finding that it is not such a record evaluated it: not what the argument is, which is read through it (MemberOfEvaluated).
    private bool TryAddressOfRecord(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, out MemoryAddress address,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VBUserDefinedTypeValue? record, out RuntimeSemanticsEvaluationResult? failed,
        out RuntimeSemanticsEvaluationResult? itself, out object? block, List<MemoryAddress>? lend = null)
    {
        address = default;
        record = null;
        failed = null;
        block = null;
        if (TryCallMadeAhead(session, context, expression, out itself))
        {
            return false;
        }

        switch (expression)
        {
            case SimpleNameExpressionNode name
                when session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol is { } symbol and ITypedSymbol { ResolvedType: VBUserDefinedType }
                    && session.Symbols.Resolver.TryGetAddress(symbol, out address):
                record = Evaluate(session, name, context).Result as VBUserDefinedTypeValue;
                block = record;
                return record is not null;

            case IndexExpressionNode element when !element.Arguments.IsDefaultOrEmpty && DenotesAVariable(session, context, element.Callee):
                var callee = EvaluatePlace(session, element.Callee, context, out block, out _);
                if (callee.Result is not VBArrayValue { IsIndeterminate: false, ItemType: VBUserDefinedType } array)
                {
                    itself = ElementOfEvaluated(session, context, element, callee);
                    return false;
                }

                block = BlockOfElements(block, callee);

                failed = EvaluateSubscripts(session, context, element.Arguments, out var indices, out var indicesKnown);
                if (failed is not null)
                {
                    return false;
                }

                // the record is the element of the array the variable holds once the subscripts are evaluated, as TryResolveElementByRefArgument finds it.
                if (MayResizeTheArray(session, context, element.Callee, element.Arguments, default)
                    && EvaluatePlace(session, element.Callee, context, out block, out _) is { Result: VBArrayValue { IsIndeterminate: false } after } reread)
                {
                    (array, block) = (after, BlockOfElements(block, reread));
                }

                if (!indicesKnown || array[indices] is not VBUserDefinedTypeValue held)
                {
                    failed = indicesKnown
                        ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, element.SourceLocation,
                            string.Join(", ", indices)))
                        : null;
                    return false;
                }

                record = held;
                if (session.Storage is not Execution.Memory.SessionStorage storage)
                {
                    return false;
                }

                if (lend is null)
                {
                    return storage.TryAddressOfElement(array, array.IndexOf(indices), out address);
                }

                if (!storage.TryLendElement(array, array.IndexOf(indices), out address))
                {
                    return false;
                }

                lend.Add(address);
                return true;

            case MemberAccessExpressionNode { Owner: { } owner } nested
                when TryAddressOfRecord(session, context, owner, out var outer, out var outerRecord, out failed, out itself, out block, lend):
                var layout = VBUserDefinedTypeLayout.Of(outerRecord, PointerWidthOf(session));
                var index = FieldIndexOf(layout.Fields, nested.Member.IdentifierName);
                if (index < 0 || outerRecord.FieldAt(index) is not VBUserDefinedTypeValue inner)
                {
                    itself = MemberOfEvaluated(session, context, nested, RuntimeSemanticsEvaluationResult.Success(outerRecord));
                    return false;
                }

                address = new MemoryAddress(outer.Value + layout.Fields[index].Offset);
                record = inner;
                return true;

            // the call above said what the owner is: the expression is its member.
            case MemberAccessExpressionNode nested:
                itself = MemberOfEvaluated(session, context, nested, itself);
                return false;

            default:
                return false;
        }
    }

    private static int PointerWidthOf(IRuntimeSession session) => session.Environment.Is64Bit ? sizeof(long) : sizeof(int);

    // whether what is given to a parameter of a type of its own passed by address (StrPtr, ObjPtr) is given at its address: a variable of the type, or a
    // Variant holding a value of it. A fixed-length String is its characters, and is given a String made of them, as anything else is a temporary of the type.
    private static bool HoldsValueOf(VBParameterSymbol parameter, VBType declared, Func<VBTypedValue?> current)
        => declared is not VBFixedStringType
            && (IsOfTypeAtItsAddress(parameter, declared)
                || declared is VBVariantType && current() is VBVariantValue { TypedValue: not VBFixedStringValue and var held }
                    && IsOfTypeAtItsAddress(parameter, held.TypeInfo));

    // an object parameter passed by address (ObjPtr) takes an object of any class, which is where it is whatever it is declared as.
    private static bool IsOfTypeAtItsAddress(VBParameterSymbol parameter, VBType type)
        => parameter.ResolvedType is VBObjectType ? type is VBObjectType or VBClassType : IsOfDeclaredType(parameter, type);

    // a variable-length String variable's bytes are the address of its characters, which nothing but its declared type tells from a fixed-length one's, and
    // an object variable's the address of the interface of its object its declared type says: what gives its address away says so of it
    // (SessionStorage.HoldsString, HoldsObject).
    private static void HoldsPointer(IRuntimeSession session, MemoryAddress address, VBType? declared)
    {
        if (session.Storage is not Execution.Memory.SessionStorage storage)
        {
            return;
        }

        if (declared is VBStringType and not VBFixedStringType)
        {
            storage.HoldsString(address);
        }
        else if (declared is VBObjectType or VBClassType)
        {
            storage.HoldsObject(address, declared);
        }
    }

    // the size of a VARIANT, in a 32-bit and a 64-bit environment.
    private const int VariantSize32 = 16;
    private const int VariantSize64 = 24;

    // the element, at its address in the block the array's elements are laid out in (VarPtr), lent to the call made with it until the caller gives it back
    // (borrowed). An element whose cell cannot be written yet (the inert one an element of an object or a Variant array starts with) is given one that can,
    // holding its default, as an assignment to it would. A callee that is not a variable (a function, a property) is not reached into: its element is a
    // value.
    // Once the subscripts are evaluated, an element that is not bound is passed as what they select - an error, or a value - and they are not evaluated again
    // (MS-VBA evaluates them once: a subscript outside the bounds is error 9, raised by the call's argument).
    // atItsAddress: the element's address is what is passed (VarPtr), and nothing is lent.
    // An element of a fixed-size array field of a record is in the record, at the field's offset, and so is a parameter bound to it: the record's place is
    // found first, and the array is the record's field, so that what selects the record is evaluated once. A record element of an array is lent to the call
    // (TryAddressOfRecord). A Declare is given the element of the array as any other (VBArrayElementLocation), and one of an array a record holds where it is
    // in the variable that holds the record (PlaceInVariableBinding).
    private bool TryResolveElementByRefArgument(
        IRuntimeSession session, RuntimeEvaluationContext context, IndexExpressionNode element, VBParameterSymbol parameter, List<MemoryAddress> borrowed,
        out VBRuntimeReference reference, out RuntimeSemanticsEvaluationResult? evaluated, bool external = false, bool atItsAddress = false,
        bool stringArrayOnly = false)
    {
        reference = VBRuntimeReference.NullRef;
        evaluated = null;
        if (element.Arguments.IsDefaultOrEmpty || !DenotesAVariable(session, context, element.Callee))
        {
            return false;
        }

        // an element of the array a public variable of an object holds, named as its member (b.V(0), Me.V(0), .V(0) in a With block of the object, a nested
        // one too), is a copy, as the variable itself is (MS-VBA, observed in Excel). Named by itself in its own class (V(0)) it is
        // the element, bound below.
        var member = element.Callee as MemberAccessExpressionNode;
        var ownerType = member?.Owner is { } instance ? DeclaredTypeOfOwner(session, context, instance) : null;
        if (member is not null && (member.Owner is not null ? ownerType is VBClassType : IsAnObject(context.EnclosingWithTarget)))
        {
            return false;
        }

        // where evaluating the array can call something, its declared type is asked first, so that the call is made once, by the path that takes the argument.
        // stringArrayOnly, a Declare's ByVal String: the element of a String array is written back, not one of what a Variant holds.
        if (stringArrayOnly || MayCall(session, context, element.Callee))
        {
            var asDeclared = DecidedTypeOf(session, context, element.Callee);
            if (asDeclared is VBArrayType declaredArray ? !IsGivenInPlace(parameter, declaredArray.ItemType, external) : stringArrayOnly)
            {
                return false;
            }
        }

        VBTypedValue? held;
        object? block = null;
        MemoryAddress? inRecord = null;
        RuntimeSemanticsEvaluationResult? indexed = null;
        RuntimeSemanticsEvaluationResult? ownerResult = null;
        if ((!external || atItsAddress) && member is { Owner: { } recordOwner } && ownerType is VBUserDefinedType recordType
            && recordType.Field(member.Member.IdentifierName) is { ResolvedType: VBFixedSizeArrayType }
            && TryAddressOfRecord(session, context, recordOwner, out var start, out var record, out evaluated, out ownerResult, out _,
                atItsAddress ? null : borrowed))
        {
            var fields = VBUserDefinedTypeLayout.Of(record, PointerWidthOf(session)).Fields;
            var index = FieldIndexOf(fields, member.Member.IdentifierName);
            if (index < 0)
            {
                return false;
            }

            held = record.FieldAt(index);
            inRecord = new MemoryAddress(start.Value + fields[index].Offset);
        }
        else if (evaluated is not null)
        {
            return false;
        }
        else
        {
            var callee = MemberOfEvaluated(session, context, member!, ownerResult) ?? EvaluatePlace(session, element.Callee, context, out block, out _);
            held = callee.IsSuccess ? callee.Result : null;
            indexed = callee;
        }

        while (held is VBVariantValue { TypedValue: var wrapped })
        {
            held = wrapped;
        }

        if (held is not VBArrayValue { IsIndeterminate: false } array || !IsGivenInPlace(parameter, array.ItemType, external))
        {
            // an element that is a fixed-length String is passed by TryPassFixedString.
            evaluated = held is VBArrayValue { ItemType: VBFixedStringType } ? null : ElementOfEvaluated(session, context, element, indexed);
            return false;
        }

        if (EvaluateSubscripts(session, context, element.Arguments, out var indices, out var indicesKnown) is { } failed)
        {
            evaluated = failed;
            return false;
        }

        // the element is the one of the array the variable holds once its subscripts are evaluated (EvaluateSubscriptsFirst): read again when they may
        // have resized it. What was read first tells only whether an element of it can be passed; a variable declared as an array still holds one.
        if (inRecord is null && MayResizeTheArray(session, context, element.Callee, element.Arguments, default)
            && EvaluatePlace(session, element.Callee, context, out block, out _).Result is VBArrayValue { IsIndeterminate: false } after)
        {
            array = after;
        }

        // a subscript that is not known selects an element that could be any of them: what is passed is not known either.
        if (!indicesKnown)
        {
            evaluated = RuntimeSemanticsEvaluationResult.Success(array.ItemType.CreateIndeterminateValue());
            return false;
        }

        // an element held as bytes keeps no cell, and any cell of it can be written: its subscripts are checked without making one.
        var bytes = array.ElementEncoding != RecordFieldEncoding.None;
        var cell = bytes ? null : array.GetElementHandle(indices);
        if (bytes ? array.IndexOf(indices) < 0 : cell is null)
        {
            evaluated = RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, element.SourceLocation,
                string.Join(", ", indices)));
            return false;
        }

        if (cell is not null && !cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            array.TrySetElement(BindingKnowledge.NewCell(array.ItemType.DefaultValue.RuntimeValue, isKnown: true), indices);
            cell = array.GetElementHandle(indices)!;
        }

        // an element of a param array given a variable is the variable (MS-VBAL §5.3.1.5): passed on, it is the variable's declared type that what the callee
        // assigns is coerced to, as an assignment to the element is (VariantReferenceBindingHandle). A Declare's As Any is given the element, a Variant.
        var itemType = cell is null ? array.ItemType : VariantReferenceBindingHandle.DeclaredTypeOf(cell, array.ItemType);
        if (IsReadAsAVariant(parameter, array.ItemType, itemType))
        {
            evaluated = array[indices] is { } referred ? RuntimeSemanticsEvaluationResult.Success(referred) : null;
            return false;
        }

        // the elements of an array are side by side, at the addresses MS-VBA gives them: those of a fixed-size array field of a record
        // in the record, at the field's offset, and those of any other array in a block of the array's own.
        if (inRecord is { } fieldStart)
        {
            var width = VBUserDefinedTypeLayout.WidthOf(array.ItemType, PointerWidthOf(session));
            reference = new VBRuntimeReference(new MemoryAddress(fieldStart.Value + array.IndexOf(indices) * width),
                atItsAddress ? array.ItemType : ReferencedType(parameter, array.ItemType));
            return true;
        }

        if (atItsAddress)
        {
            if (session.Storage is not Execution.Memory.SessionStorage storage || !storage.TryAddressOfElement(array, array.IndexOf(indices), out var laidOut))
            {
                return false;
            }

            reference = new VBRuntimeReference(laidOut, array.ItemType);
            return true;
        }

        // an element of a fixed-size array a record holds, given to a Declare, is where it is in the block the record is in (EvaluatePlace): a binding over
        // the element says which block that is, at an address of its own for as long as the call runs (borrowed). The elements of a resizable array are a
        // block of their own, which the element is lent in below.
        if (external && array is VBFixedSizeArrayValue && block is { } inBlock && !ReferenceEquals(inBlock, array))
        {
            var place = new Execution.PlaceInVariableBinding(cell ?? array.GetElementHandle(indices)!, inBlock);
            if (!session.Storage.TryAllocate(array.ItemType.DefaultValue.Size, place, out var bound))
            {
                return false;
            }

            borrowed.Add(bound);
            reference = new VBRuntimeReference(bound, parameter.ResolvedType is VBUnknownType ? array.ItemType : ReferencedType(parameter, array.ItemType),
                new VBArrayElementLocation(array, indices));
            return true;
        }

        // the parameter is bound where the element is (VarPtr), as one given a variable is bound at the variable's address: what is read and written there is
        // the element's own cell. The address is lent to the call, and the array held until the caller gives it back (borrowed).
        if (session.Storage is not Execution.Memory.SessionStorage lender || !lender.TryLendElement(array, array.IndexOf(indices), out var address))
        {
            evaluated = array[indices] is { } value ? RuntimeSemanticsEvaluationResult.Success(value) : null;
            return false;
        }

        borrowed.Add(address);
        reference = external
            ? new VBRuntimeReference(address, parameter.ResolvedType is VBUnknownType ? array.ItemType : ReferencedType(parameter, itemType),
                new VBArrayElementLocation(array, indices))
            : new VBRuntimeReference(address, ReferencedType(parameter, itemType));
        return true;
    }

    // MS-VBAL §5.3.1.11: a field of a record held by a variable is a variable too, and a ByRef parameter is a second name for it: what the callee assigns is
    // the field's (MVVM's `ConnectToConnectionPoint ..., This.Cookie` reads the cookie the call wrote there). The parameter is bound where the field is, in
    // the record, at its offset (VarPtr), and reads there the field's own cell, or a binding over a field that is a record itself, a Variant or an array,
    // which has no cell of its own (RecordFieldBinding, MVVM's `ConnectToConnectionPoint Me, This.RefIID, ...`). A record element of an array is lent to the call, as
    // an element passed itself is (borrowed). In a With block of a record, `.X` is the field of the With block variable (MS-VBAL §5.4.2.21), which is the
    // record variable itself when the With expression is one (MS-VBA, observed in Excel): its cell, as the cell of a field of a record that is not where a
    // variable is, is given an address for as long as the call runs, which the caller gives back (borrowed).
    private bool TryResolveRecordFieldByRefArgument(
        IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access, VBParameterSymbol parameter, List<MemoryAddress> borrowed,
        out VBRuntimeReference reference, out RuntimeSemanticsEvaluationResult? evaluated, bool external)
    {
        reference = VBRuntimeReference.NullRef;
        evaluated = null;
        RuntimeSemanticsEvaluationResult? ownerResult = null;
        VBTypedValue? held = null;
        object? block = null;
        MemoryAddress? recordAt = null;
        var asAny = external && parameter.ResolvedType is VBUnknownType;
        if (access.Owner is { } called && MayCall(session, context, called)
            && TryReadDeclaredField(session, context, access, out var declaredAs) && (declaredAs is null || !IsGivenInPlace(parameter, declaredAs, external)))
        {
            return false;
        }

        if (access.Owner is { } owner)
        {
            if (TryAddressOfRecord(session, context, owner, out var where, out var addressed, out var failed, out ownerResult, out var addressedIn, borrowed))
            {
                (held, recordAt, block) = (addressed, where, addressedIn);
                ownerResult = RuntimeSemanticsEvaluationResult.Success(addressed);
            }
            else if (failed is not null)
            {
                ownerResult = failed;
            }
            else if (DenotesAVariable(session, context, owner))
            {
                ownerResult ??= EvaluatePlace(session, owner, context, out block, out _);
                held = ownerResult.Value.Result;
            }
        }
        else
        {
            (held, block) = (context.EnclosingWithTarget, context.EnclosingWithBlock);
        }

        while (held is VBVariantValue { TypedValue: var wrapped })
        {
            held = wrapped;
        }

        if (held is not VBUserDefinedTypeValue { IsIndeterminate: false } record
            || record.TypeInfo is not VBUserDefinedType recordType
            || recordType.Field(access.Member.IdentifierName) is not { ResolvedType: { } fieldType } field)
        {
            evaluated = MemberOfEvaluated(session, context, access, ownerResult);
            return false;
        }

        // a Declare's As Any parameter is given the field where it is in the record (MS-VBA, observed in Excel: RtlMoveMemory r.A, src, 8 writes r.A and the
        // field after it). The binding over the field tells the call which field it is, and the call gives the function the field's address in a copy of
        // the record (DeclaredProcedureProvider), so the binding has an address of its own, even for a record that has one in storage.
        var overTheField = Execution.RecordFieldBinding.IsFor(fieldType) || asAny;
        var cell = overTheField ? null : record.GetFieldHandle(access.Member.IdentifierName);
        if (!overTheField && (cell is null || !cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
            || !IsGivenInPlace(parameter, fieldType, external))
        {
            evaluated = fieldType is VBFixedStringType ? null : MemberOfEvaluated(session, context, access, ownerResult);
            return false;
        }

        var referenced = asAny ? fieldType : ReferencedType(parameter, fieldType);
        if (recordAt is { } start && !asAny)
        {
            var fields = VBUserDefinedTypeLayout.Of(record, PointerWidthOf(session)).Fields;
            reference = new VBRuntimeReference(new MemoryAddress(start.Value + fields[FieldIndexOf(fields, access.Member.IdentifierName)].Offset), referenced);
            return true;
        }

        cell ??= new Execution.RecordFieldBinding(session, record, recordType.Fields().ToList().IndexOf(field), fieldType);

        // a record that is a field or an element itself is inline in the block it is in (EvaluatePlace), and the function is given the field where it is
        // there (PlaceInVariableBinding): RtlMoveMemory r.P.Y, src, 8 writes r.P.Y and the field after r.P. A record a variable holds is that variable.
        if (asAny && block is { } inBlock && !ReferenceEquals(inBlock, record))
        {
            cell = new Execution.PlaceInVariableBinding(cell, inBlock);
        }

        if (!session.Storage.TryAllocate(fieldType.DefaultValue.Size, cell, out var address))
        {
            return false;
        }

        borrowed.Add(address);
        reference = new VBRuntimeReference(address, referenced);
        return true;
    }

    // the variables passed as a variable of the parameter's own, assigned what the parameter holds: the call returned. The first one written comes first, a
    // named one too, whatever order they were bound in. A call that raised an error leaves them as they were (MS-VBA, observed in Excel). The error of
    // finding an element or a field again is the call's; so are the type mismatch of an object the variable cannot hold and what a
    // Class_Terminate run by the assignment left unhandled (ISessionErrorState.Untrappable).
    private RuntimeSemanticsEvaluationResult? WriteBack(IRuntimeSession session, RuntimeEvaluationContext context, List<MemoryAddress> borrowed)
    {
        IWrittenBackArgument? first = null;
        List<IWrittenBackArgument>? several = null;
        foreach (var address in borrowed)
        {
            // an element lent to the call was written where it is.
            if (session.Storage is Execution.Memory.SessionStorage storage && storage.IsLentElement(address)
                || !session.Storage.TryRead(address, out var passed) || passed is not IWrittenBackArgument argument)
            {
                continue;
            }

            if (first is null)
            {
                first = argument;
            }
            else
            {
                (several ??= [first]).Add(argument);
            }
        }

        if (several is null)
        {
            return first is null ? null : WriteBack(session, context, first);
        }

        foreach (var argument in several.OrderBy(static written => written.Argument.SourceLocation.Range.Start))
        {
            if (WriteBack(session, context, argument) is { } failed)
            {
                return failed;
            }
        }

        return null;
    }

    private RuntimeSemanticsEvaluationResult? WriteBack(IRuntimeSession session, RuntimeEvaluationContext context, IWrittenBackArgument argument)
    {
        if (argument is ObjectArgument instance)
        {
            return SetBack(session, context, instance);
        }

        if (argument is Execution.FixedStringArgument fixedString)
        {
            return fixedString.TryWriteBack(session.Symbols.Resolver) ? null : WriteBackTo(session, context, fixedString);
        }

        return null;
    }

    // MS-VBAL §5.3.1.11: the variable Set-assigned what the parameter given it holds. An element or a field is the one the argument selects now, whatever the
    // call changed: MS-VBA evaluates it again when the call returned, the calls in it too (observed in Excel). Its error is the call's.
    private RuntimeSemanticsEvaluationResult? SetBack(IRuntimeSession session, RuntimeEvaluationContext context, ObjectArgument passed)
    {
        if (passed.FoundThrough is not { } parameter)
        {
            return SetBack(session, passed, passed.Variable);
        }

        ForgetCallsIn(session, context, passed.Argument);
        List<MemoryAddress> found = [];
        try
        {
            if (TryResolveByRefArgument(session, context, passed.Argument, parameter, found, out var again, out var evaluated))
            {
                return SetBack(session, passed, again);
            }

            var refused = evaluated ?? Evaluate(session, passed.Argument, context);
            return refused.IsSuccess ? null : Unvalued(refused);
        }
        finally
        {
            GiveBack(session, found, returned: true);
        }
    }

    // place: where the variable is; null for the result variable of the function whose code made the call.
    private RuntimeSemanticsEvaluationResult? SetBack(IRuntimeSession session, ObjectArgument passed, VBRuntimeReference? place)
    {
        var activation = session.CallStack.Current as Execution.Frames.CallStackFrame;
        IBindingHandle? cell = null;
        if (place is { } variable
            ? !session.Symbols.Resolver.TryRead(variable, passed.DeclaredType, out cell)
            : activation is null)
        {
            return null;
        }

        // a parameter that still holds the variable's object changes nothing.
        var held = passed.Held;
        var current = cell is null ? activation!.ReturnValue : passed.DeclaredType.CreateValue(cell);
        if (current is VBObjectValue same && same.Value.Equals(held.Value))
        {
            return null;
        }

        var coerced = SetCoercion!.EvaluateSetCoercion(session, passed.Argument, held, passed.DeclaredType);
        if (!coerced.IsSuccess)
        {
            return Unvalued(coerced);
        }

        if (cell is null)
        {
            activation!.ReturnValue = ObjectReferences.AssignResult(session, activation.ResultCell, coerced.Result!);
        }
        else
        {
            var before = ObjectReferences.HeldIn(session, cell);
            cell.Store(session.Symbols.Resolver, coerced.Result!);
            ObjectReferences.Rebind(session, cell, before);
        }

        // a call whose assignment ended the program has no answer to give, as one the program was stopped in has none (ISessionHalt.Pending).
        return session.Halt.Pending is not null ? RuntimeSemanticsEvaluationResult.InternalError()
            : session.Errors.Untrappable is { } untrappable ? RuntimeSemanticsEvaluationResult.Error(untrappable) : null;
    }

    // MS-VBA evaluates the target of a fixed-length String argument twice, its subscripts and the calls in them, and writes to the variable the second
    // evaluation selects (observed in Excel). The second one comes once the call returned, and sees what the call changed.
    private RuntimeSemanticsEvaluationResult? WriteBackTo(IRuntimeSession session, RuntimeEvaluationContext context, Execution.FixedStringArgument passed)
    {
        ForgetCallsIn(session, context, passed.Argument);
        if (TryFixedStringCell(session, context, passed.Argument, out var cell, out var length, out var evaluated))
        {
            passed.WriteTo(session.Symbols.Resolver, cell, length);
            return null;
        }

        return evaluated is { IsSuccess: false } failed ? Unvalued(failed) : null;
    }

    // what was known of the calls in an argument until its call was bound (CallStackFrame.Hoist) is not taken when the argument is evaluated again: a member
    // call lets go of it only when it is over.
    private void ForgetCallsIn(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument)
    {
        if (session.CallStack.Current is not CallStackFrame { Known: not null } frame)
        {
            return;
        }

        var bound = BoundTreeOf(session, argument, context);
        foreach (var known in ArgumentOrder.CallsIn(bound).Concat(ArgumentOrder.NewIn(bound)))
        {
            frame.Unhoist(known.Expression);
        }
    }

    // what the arguments of a call were given to be passed as: the call is over, and returned or not. The object a parameter's own variable holds is let go
    // of, unless the program stopped or the error ends it, which unwinds nothing (RuntimeProcedureInvoker.AnErrorEndsTheProgram).
    private void GiveBack(IRuntimeSession session, List<MemoryAddress> borrowed, bool returned)
    {
        foreach (var address in borrowed)
        {
            // an element is where it was: only the address it was lent at is given back.
            if (session.Storage is Execution.Memory.SessionStorage storage && storage.TryGiveBackElement(address))
            {
                continue;
            }

            if (session.Storage.TryRead(address, out var passed) && passed is ObjectArgument instance
                && (returned || session.Halt.Pending is null && ProcedureInvoker is not RuntimeProcedureInvoker { AnErrorEndsTheProgram: true }))
            {
                ObjectReferences.Release(session, instance);
            }

            session.Storage.TryDeallocate(address);
        }

        borrowed.Clear();
    }

    // an object variable - named, a field of a record, an element of an array, the result variable of the function whose code this is - given to a ByRef
    // parameter declared as another class or as Object: the variable of its own the parameter is bound to, given an address for as long as the call runs, which
    // the caller gives back (borrowed), after the variable was Set to what it holds (ObjectArgument, WriteBack). evaluated: what the argument is when it was
    // evaluated and is not passed so - an error, or its value - for it not to be evaluated again.
    private bool TryPassObject(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument, BoundNode? bound,
        VBParameterSymbol parameter, List<MemoryAddress> borrowed, out VBRuntimeReference reference, out RuntimeSemanticsEvaluationResult? evaluated)
    {
        reference = VBRuntimeReference.NullRef;
        evaluated = null;
        if (AssumesVariables || Observation is not null || SetCoercion is null
            || ObjectVariableTypeOf(session, context, argument, bound, out var symbol) is not { } declared || IsOfDeclaredType(parameter, declared))
        {
            return false;
        }

        VBRuntimeReference? variable = null;
        VBTypedValue? value;
        if (symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
        {
            value = (session.CallStack.Current as Execution.Frames.CallStackFrame)?.ReturnValue;
        }
        else if (TryResolveByRefArgument(session, context, argument, ByRefVariantOf(parameter), borrowed, out var named, out evaluated)
            && session.Symbols.Resolver.TryRead(named, declared, out var cell))
        {
            variable = named;
            value = declared.CreateValue(cell);

            // an element and a field declared As New are given an object when they are referred to (MS-VBAL §2.5.1), as a variable was above.
            if (value is VBObjectValue empty && empty.IsNothing() && declared is VBClassType { Symbol: { } classModule }
                && IsDeclaredAsNew(session, context, argument is IndexExpressionNode element ? element.Callee : argument))
            {
                var created = AutoInstantiate(session, cell, classModule, isDefaultInstance: false);
                if (!created.IsSuccess)
                {
                    evaluated = created;
                    return false;
                }

                value = created.Result;
            }
        }
        else
        {
            // what selects an element or a field may have been evaluated.
            if (evaluated is null && argument is not SimpleNameExpressionNode)
            {
                evaluated = Evaluate(session, argument, context);
            }

            return false;
        }

        if (value is not VBObjectValue instance)
        {
            return false;
        }

        // the object as of now: the value is a view of the variable.
        var coerced = SetCoercion.EvaluateSetCoercion(session, argument, new VBObjectValue(instance.Value), parameter.ResolvedType);
        if (!coerced.IsSuccess || coerced.Result is not VBObjectValue given)
        {
            evaluated = coerced;
            return false;
        }

        var passed = new ObjectArgument(given, argument, declared, variable, symbol is null ? ByRefVariantOf(parameter) : null);
        if (!session.Storage.TryAllocate(given.Size, passed, out var address))
        {
            evaluated = coerced;
            return false;
        }

        borrowed.Add(address);
        ObjectReferences.Rebind(session, passed, ObjectReferences.Held.None);
        reference = new VBRuntimeReference(address);
        return true;
    }

    // the declared type of the variable an argument is, when it is one declared as a class or as Object, without evaluating anything of it, and its symbol
    // when the argument is its name. Null for any other argument, which is passed as a value: Me, the default instance of a class, a WithEvents variable, which
    // keeps its object and its handlers, and a public variable named as a member of an object (MS-VBA copies these last two, observed in Excel).
    private VBType? ObjectVariableTypeOf(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument, BoundNode? bound, out Symbol? symbol)
    {
        symbol = null;
        VBType? declared;
        switch (argument)
        {
            case SimpleNameExpressionNode name:
                symbol = (bound as BoundVariable)?.Variable ?? session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol;
                declared = (symbol as ITypedSymbol)?.ResolvedType;
                break;

            case MemberAccessExpressionNode access when ResolveNamespaceQualified(session, context, access) is { } qualified:
                symbol = qualified;
                declared = (symbol as ITypedSymbol)?.ResolvedType;
                break;

            case MemberAccessExpressionNode access when access.Owner is { } owner
                ? DeclaredTypeOfOwner(session, context, owner) is VBUserDefinedType
                : IsRecord(context.EnclosingWithTarget):
            case IndexExpressionNode element when DenotesAVariable(session, context, element) && DenotesAVariable(session, context, element.Callee):
                declared = DeclaredTypeOf(session, argument, context);
                break;

            default:
                return null;
        }

        if (declared is not (VBClassType or VBObjectType))
        {
            return null;
        }

        var isOwnResult = symbol is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && symbol.Uri.AbsoluteUri == context.Scope.AbsoluteUri;
        return symbol is null || isOwnResult
            || IsAVariable(symbol) && !symbol.GetProperty(SymbolProperties.WithEvents)
                && symbol is not (VBParameterSymbol { IsImplicitMe: true } or VBPredeclaredInstanceSymbol)
            ? declared
            : null;
    }

    // a fixed-length String variable - named, a field of a record, an element of an array - given to a String reference parameter: the String of its own the
    // parameter is bound to, given an address for as long as the call runs, which the caller gives back (borrowed) and the variable is let to then
    // (FixedStringArgument, WriteBack). An element or a field declared as one is found again then; a named variable, the same whatever the call did, is not.
    // evaluated: the error finding the variable raised, which is the call's.
    private bool TryPassFixedString(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument, List<MemoryAddress> borrowed,
        out VBRuntimeReference reference, out RuntimeSemanticsEvaluationResult? evaluated)
    {
        reference = VBRuntimeReference.NullRef;
        if (!TryFixedStringCell(session, context, argument, out var cell, out var length, out evaluated)
            || cell.Value is not { BoxedValue: string text })
        {
            return false;
        }

        // an analysis evaluates it once: what it evaluates it observes.
        var again = IsUnobserved && argument is not SimpleNameExpressionNode
            && PlaceTypeOf(session, context, BoundTreeOf(session, argument, context)) is VBFixedStringType;
        var passed = new Execution.FixedStringArgument(again ? null : cell, length, argument, text);
        if (!session.Storage.TryAllocate(VBStringType.TypeInfo.DefaultValue.Size, passed, out var address))
        {
            return false;
        }

        borrowed.Add(address);
        reference = new VBRuntimeReference(address, null);
        return true;
    }

    // the declared type of a variable, an element or a field, by the declared types of what it is in, read without evaluating any of it.
    // Null for what those do not decide: an element of an array a Variant holds, a member of an object.
    private static VBType? PlaceTypeOf(IRuntimeSession session, RuntimeEvaluationContext context, BoundNode place)
    {
        switch (place)
        {
            case BoundVariable { Variable: ITypedSymbol { ResolvedType: { } declared } }:
                return declared;
            case BoundQualifiedName { Member: ITypedSymbol { ResolvedType: { } declared } }:
                return declared;
            case BoundIndex { Callee: var callee }:
                return PlaceTypeOf(session, context, callee) is VBArrayType { ItemType: { } item } ? item : null;
            case BoundMember { DeclaredClass: null, Member: null, IsLateBound: false } member:
                var owner = member.Owner is { } named ? PlaceTypeOf(session, context, named) : RecordBlockTypeOf(context);
                if (owner is not VBUserDefinedType record
                    || CurrentTypes.Of(session.Symbols.Resolver, record).Field(member.Access.Member.IdentifierName) is not { ResolvedType: { } fieldType })
                {
                    return null;
                }

                return member.Arguments is null ? fieldType : fieldType is VBArrayType { ItemType: { } element } ? element : null;
            default:
                return null;
        }
    }

    // the cell of the fixed-length String variable an argument is, and its length. evaluated: what the argument is when what it is in, or its subscripts, were
    // evaluated and select none - an error, or a value that is not known.
    private bool TryFixedStringCell(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode argument,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IBindingHandle? cell, out int length, out RuntimeSemanticsEvaluationResult? evaluated)
    {
        cell = null;
        length = 0;
        evaluated = null;
        var qualified = argument is MemberAccessExpressionNode qualifiedAccess ? ResolveNamespaceQualified(session, context, qualifiedAccess) : null;
        switch (argument)
        {
            case SimpleNameExpressionNode or MemberAccessExpressionNode when qualified is not null || argument is SimpleNameExpressionNode:
            {
                var bound = qualified is null ? BoundVariableOf(session, argument, context) : null;
                var symbol = bound?.Variable ?? qualified
                    ?? session.Symbols.Resolver.ResolveValue((SimpleNameExpressionNode)argument, ScopeKind.Local, context.Scope).Symbol;
                if (symbol is not ITypedSymbol typed || DeclaredTypeOf(session, symbol, typed.ResolvedType) is not VBFixedStringType declared)
                {
                    return false;
                }

                cell = bound is not null ? BindingOf(session, bound).Handle : session.Symbols.Resolver.GetValue(symbol);
                length = declared.Length;
                break;
            }

            case MemberAccessExpressionNode access:
            {
                if (access.Owner is { } called && MayCall(session, context, called)
                    && TryReadDeclaredField(session, context, access, out var declaredAs) && declaredAs is not VBFixedStringType)
                {
                    return false;
                }

                var held = context.EnclosingWithTarget;
                if (access.Owner is { } owner)
                {
                    if (!DenotesAVariable(session, context, owner))
                    {
                        return false;
                    }

                    var ownerResult = Evaluate(session, owner, context);
                    if (!ownerResult.IsSuccess)
                    {
                        evaluated = ownerResult;
                        return false;
                    }

                    held = ownerResult.Result;
                }

                while (held is VBVariantValue { TypedValue: var wrapped })
                {
                    held = wrapped;
                }

                if (held is not VBUserDefinedTypeValue { IsIndeterminate: false } record || record.TypeInfo is not VBUserDefinedType recordType
                    || recordType.Field(access.Member.IdentifierName) is not { ResolvedType: VBFixedStringType declared })
                {
                    return false;
                }

                cell = record.GetFieldHandle(access.Member.IdentifierName);
                length = declared.Length;
                break;
            }

            case IndexExpressionNode element when !element.Arguments.IsDefaultOrEmpty && DenotesAVariable(session, context, element.Callee):
            {
                // an array declared as anything else holds no fixed-length String, a Variant's included: it is not evaluated to find that out.
                if (MayCall(session, context, element.Callee)
                    && DecidedTypeOf(session, context, element.Callee) is { } asDeclared and not VBArrayType { ItemType: VBFixedStringType })
                {
                    return false;
                }

                var calleeResult = Evaluate(session, element.Callee, context);
                if (!calleeResult.IsSuccess)
                {
                    evaluated = calleeResult;
                    return false;
                }

                var held = calleeResult.Result;
                while (held is VBVariantValue { TypedValue: var wrapped })
                {
                    held = wrapped;
                }

                if (held is not VBArrayValue { IsIndeterminate: false, ItemType: VBFixedStringType declared } array)
                {
                    return false;
                }

                if (EvaluateSubscripts(session, context, element.Arguments, out var indices, out var indicesKnown) is { } failed)
                {
                    evaluated = failed;
                    return false;
                }

                if (!indicesKnown)
                {
                    evaluated = RuntimeSemanticsEvaluationResult.Success(declared.CreateIndeterminateValue());
                    return false;
                }

                if (array.GetElementHandle(indices) is not { } elementCell)
                {
                    evaluated = RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.SubscriptOutOfRange, element.SourceLocation,
                        string.Join(", ", indices)));
                    return false;
                }

                if (!elementCell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
                {
                    array.TrySetElement(BindingKnowledge.NewCell(declared.DefaultValue.RuntimeValue, isKnown: true), indices);
                    elementCell = array.GetElementHandle(indices)!;
                }

                cell = elementCell;
                length = declared.Length;
                break;
            }

            default:
                return false;
        }

        return cell is not null && cell.BindingCapabilities.HasFlag(BindingCapabilities.SetValue);
    }

    // whether an element or a field of this type is given to the parameter where it is: one of its own declared type, any to a Variant, and any to a
    // Declare's As Any.
    private static bool IsGivenInPlace(VBParameterSymbol parameter, VBType type, bool external)
        => IsOfDeclaredType(parameter, type, external) || parameter.ResolvedType is VBVariantType || external && parameter.ResolvedType is VBUnknownType;

    // whether evaluating the expression can call something, as its bound tree, which is kept, tells: a plain name, and a field or an element reached without
    // a call, do not.
    private bool MayCall(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
    {
        if (expression is SimpleNameExpressionNode)
        {
            return false;
        }

        if (ArgumentOrder.ContainsCall(BoundTreeOf(session, expression, context)))
        {
            return true;
        }

        // the subscripts of a record's array field are not nodes of the tree.
        for (var at = expression; at is not null; at = ReachedThrough(at))
        {
            if (at is IndexExpressionNode { Callee: MemberAccessExpressionNode } element && SubscriptsMayCall(session, context, element))
            {
                return true;
            }
        }

        return false;
    }

    private bool SubscriptsMayCall(IRuntimeSession session, RuntimeEvaluationContext context, IndexExpressionNode element)
    {
        foreach (var subscript in element.Arguments)
        {
            if (ArgumentOrder.ContainsCall(BoundTreeOf(session, subscript, context)) || MayCall(session, context, subscript))
            {
                return true;
            }
        }

        return false;
    }

    private static ExpressionNode? ReachedThrough(ExpressionNode expression) => expression switch
    {
        IndexExpressionNode element => element.Callee,
        MemberAccessExpressionNode access => access.Owner,
        _ => null,
    };

    // what the declared types say of the field `owner.name` names, read without evaluating any of it. type: the field's, as the record's type is now
    // (CurrentTypes: the one a declaration was bound with may not have its fields' types yet), or null when the owner is declared as no record. False when
    // they do not decide: what a Variant holds is known once read, and a type that is unresolved, unknown or a record's is told from another by the value, so
    // that what calls something there is evaluated by each path that asks.
    private static bool TryReadDeclaredField(IRuntimeSession session, RuntimeEvaluationContext context, MemberAccessExpressionNode access, out VBType? type)
    {
        type = null;
        if (access.Owner is not { } owner)
        {
            return false;
        }

        var declared = DeclaredTypeOfOwner(session, context, owner);
        if (declared is not VBUserDefinedType record)
        {
            return declared is not (null or VBUnknownType or VBUnresolvedType or VBVariantType);
        }

        type = CurrentTypes.Of(session.Symbols.Resolver, record).Field(access.Member.IdentifierName)?.ResolvedType;
        return IsDecided(type);
    }

    // the declared type of an array that is named or a field, read without evaluating it; null when that does not decide what is given in place.
    private static VBType? DecidedTypeOf(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
    {
        var type = expression is MemberAccessExpressionNode access && TryReadDeclaredField(session, context, access, out var field) && field is not null
            ? field
            : DeclaredTypeOfOwner(session, context, expression);
        return IsDecided(type) ? type : null;
    }

    private static bool IsDecided(VBType? type)
        => type is VBArrayType array ? IsDecided(array.ItemType) : type is not (null or VBUnknownType or VBUnresolvedType or VBUserDefinedType);

    // whether a variable of this declared type is one a ByRef parameter can be bound to without a copy: one of the parameter's own declared type, an
    // enumeration being the declared type Long (MS-VBAL §5.2.3.4), so a variable of one and a Long parameter, or two enumerations, are the same type. An
    // array's declared type is an array of its element type, whether it has fixed bounds or none (§5.2.3.1.3): a fixed-size array is passed to an
    // `A() As Long` parameter by reference, as a resizable one is. The element types match as they are, but that the arrays of two Enums are lent to each
    // other, and an Enum's array to a Long() parameter and a Long() to an Enum's, the last two late bound (observed in Excel: bound early, the module refuses
    // them before this is asked). A Declare's (external) array of Long is not lent an Enum's, nor its Enum's array a Long() (not recorded in Excel).
    internal static bool IsOfDeclaredType(VBParameterSymbol parameter, VBType variableType, bool external = false)
        => (parameter.ResolvedType, variableType) is (VBArrayType parameterArray, VBArrayType variableArray)
            ? IsSameDeclaredType(parameterArray.ItemType, variableArray.ItemType)
                || parameterArray.ItemType is VBEnumType && variableArray.ItemType is VBEnumType
                || !external && parameterArray.ItemType is VBLongType or VBEnumType && variableArray.ItemType is VBLongType or VBEnumType
            : IsSameDeclaredType(VBEnumType.AsDeclaredType(parameter.ResolvedType), VBEnumType.AsDeclaredType(variableType));

    // where an array of an Enum is given to a parameter that is an array of Long or of another Enum and is not lent - a function's result, or its record's
    // field, and a Property Let's value - the copy keeps the source's element type, as a lent array does (observed in Excel).
    private static VBType ArrayTakenAs(VBType parameterType, VBTypedValue value)
        => parameterType is VBArrayType { ItemType: VBLongType or VBEnumType } && value is VBArrayValue { ItemType: VBEnumType held }
            ? new VBResizableArrayType(held)
            : parameterType;

    // a class is the declared type of a declaration bound to any symbol of it: its module is defined in phases, each giving it a new symbol of the same
    // identity, and a declaration keeps the symbol it was bound to: the class as it was when its own module's declarations were bound (DefineSymbolsHandler).
    private static bool IsSameDeclaredType(VBType parameterType, VBType variableType)
        => parameterType is VBClassType parameterClass && variableType is VBClassType variableClass
            ? parameterClass.Symbol.SemanticId == variableClass.Symbol.SemanticId
            : parameterType.Equals(variableType);

    // a parameter the library only reads (StdLibByRefAttribute) is told what a variable is declared as. What is declared a Variant and refers to a variable of
    // another type (a Variant parameter, an element of a param array) is a Variant to it, and is given by value, as compiled code gives it
    // (CompiledActivation.VariantValueOf). An array stays the array it is, which IsMissing tells from a Variant that holds one.
    private static bool IsReadAsAVariant(VBParameterSymbol parameter, VBType? declaredAs, VBType refersTo)
        => declaredAs is VBVariantType && refersTo is not (VBVariantType or VBArrayType) && parameter.GetProperty(StdLibSymbolProperties.ReadsByReference);

    // MS-VBAL §5.3.1.11: a Variant parameter given a variable of another type is bound to it, and the binding knows what the variable is declared to be - the
    // binding reads as a Variant, and is assigned as that type. A parameter of the variable's own type needs nothing more than the address.
    private static VBType? ReferencedType(VBParameterSymbol parameter, VBType variableType)
        => parameter.ResolvedType is VBVariantType && !variableType.Equals(parameter.ResolvedType) ? variableType : null;

    /// <summary>
    /// The argument of a parameter passed by reference that is <paramref name="variable"/>, a variable of the activation <paramref name="frame"/> is of, as
    /// a call the interpreter makes gives it (MS-VBAL §5.3.1.11, TryResolveByRefArgument): the variable's address, and the type it is declared as when the
    /// parameter is a <c>Variant</c> and the variable is not, or is a reference parameter bound to a variable of another type. What compiled code gives a
    /// <c>Variant</c> parameter of a procedure of the workspace, of a <c>Variant</c> variable or parameter of its activation.
    /// </summary>
    /// <param name="frame">The frame of the activation the variable is of.</param>
    /// <param name="variable">The variable.</param>
    /// <param name="parameter">The parameter it is given to.</param>
    /// <param name="reference">The argument.</param>
    /// <returns><see langword="false"/> when the variable has no address, or cannot be assigned: the interpreter then makes the call.</returns>
    internal static bool TryReferenceTo(Execution.Frames.CallStackFrame frame, Symbol variable, VBParameterSymbol parameter, out VBRuntimeReference reference)
    {
        reference = VBRuntimeReference.NullRef;
        if (variable is not ITypedSymbol typed || !frame.TryGetAddress(variable, out var address) || !frame.TryResolve(variable, out var binding)
            || !binding.BindingCapabilities.HasFlag(BindingCapabilities.SetValue))
        {
            return false;
        }

        var declared = frame.TryGetReferencedType(variable, out var referenced) ? referenced : typed.ResolvedType;
        reference = new VBRuntimeReference(address, ReferencedType(parameter, declared));
        return true;
    }

    // the declared type of the variable a name is: its own, unless the name is a reference parameter of the current activation bound to a variable of another
    // type - which is the variable it hands on when it is passed by reference again.
    private static VBType DeclaredTypeOf(IRuntimeSession session, Symbol symbol, VBType declared)
        => session.CallStack.Current is { } current && current.TryGetReferencedType(symbol, out var referenced) ? referenced : declared;

    // an argument not bound with the call is converted as one that was is: from its 80 bits by a call bound early, from what it stores by one bound late.
    // givenTo: what an object in parentheses is given to (EvaluateArgument), the parameter or none.
    private RuntimeSemanticsEvaluationResult? EvaluateUnboundArgument(
        IRuntimeSession session, ExpressionNode argument, VBType destination, RuntimeEvaluationContext context, ExpressionNode? takenThrough,
        VBParameterSymbol? givenTo)
    {
        var written = argument is NamedArgumentNode named ? named.Value : argument;
        return written is not (MissingArgumentNode or AddressOfExpressionNode) && BoundTreeOf(session, written, context) is var node && IsWide(node)
            && !(takenThrough is not null && IsTakenLate(session, context, argument, takenThrough))
                ? EvaluateLetCoercedTo(session, node, destination, context)
            : IsWrittenInParentheses(argument) ? EvaluateArgument(session, BoundTreeOf(session, WrittenValueOf(argument), context), context, givenTo)
            : EvaluateIndexArgument(session, argument, context);
    }

    // MissingArgumentNode is a placeholder, not a value: null, which is error 9 where a subscript is needed (EvaluateSubscripts) - it is not silently
    // skipped the way the static evaluator's own type-checking pass can afford to.
    private RuntimeSemanticsEvaluationResult? EvaluateIndexArgument(IRuntimeSession session, ExpressionNode argument, RuntimeEvaluationContext context)
        => argument switch
        {
            MissingArgumentNode => null,
            NamedArgumentNode named => Evaluate(session, named.Value, context),
            // AddressOf's Target names a procedure to reference, never one to call or read a value
            // from, so this never delegates to Evaluate the way every other argument shape does.
            AddressOfExpressionNode addressOf => EvaluateAddressOf(session, addressOf, context),
            _ => Evaluate(session, argument, context),
        };

    // MS-VBAL §5.6.16.8: the address of the procedure the target names, a LongPtr (MS-VBA, observed in Excel) - what is no procedure of a
    // standard module is a compile error the static semantics raise first (VBC09364, VBC09367).
    private RuntimeSemanticsEvaluationResult EvaluateAddressOf(IRuntimeSession session, AddressOfExpressionNode addressOf, RuntimeEvaluationContext context)
    {
        var procedure = addressOf.Target switch
        {
            SimpleNameExpressionNode name => session.Symbols.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope).Symbol,
            MemberAccessExpressionNode access => ResolveNamespaceQualified(session, context, access),
            _ => null,
        };

        if (procedure is not (VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
            || session.Storage is not Execution.Memory.SessionStorage storage)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        if (!storage.TryGetProcedureAddress(procedure, out var address))
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.OutOfMemory, addressOf.SourceLocation,
                addressOf.Target.ToString()));
        }

        // the address of a stub of the session's own, which native code in the process that runs the program would call into.
        Execution.External.Native.SessionTrustedLibraries.AddressGiven(session, "AddressOf");
        return RuntimeSemanticsEvaluationResult.Success(
            session.Environment.Is64Bit ? new VBLongLongValue(address.Value) : new VBLongValue(unchecked((int)address.Value)));
    }

    // what EvaluateIndexArgument evaluates an argument to, from the node it was bound to with the call. One the call's binding did not bind - an
    // omitted argument, AddressOf, an argument written ByVal - is evaluated as it is written, bound on its own.
    private RuntimeSemanticsEvaluationResult? EvaluateBoundArgument(IRuntimeSession session, BoundNode value, RuntimeEvaluationContext context)
        => value is BoundLate || value.Expression is MissingArgumentNode or AddressOfExpressionNode
            ? EvaluateIndexArgument(session, value.Expression, context)
            : EvaluateBoundNode(session, value, context);

    private static bool TryGetIntegralSubscript(VBTypedValue? value, out int subscript)
    {
        switch (value)
        {
            case VBIntegerValue integer: subscript = integer.Value; return true;
            case VBLongValue @long: subscript = @long.Value; return true;
            default: subscript = 0; return false;
        }
    }

    // the default member of the owner, called with the name after the bang, and the access stated as one.
    private RuntimeSemanticsEvaluationResult AccessThroughDictionary(
        IRuntimeSession session, RuntimeEvaluationContext context, DictionaryAccessExpressionNode dictionaryAccess, VBTypedValue owner)
    {
        var assumedBefore = AssumedSoFar;
        var result = CallThroughDictionary(session, context, dictionaryAccess, dictionaryAccess, owner, out var isRecursive);
        ObserveMemberAccess(session, context, dictionaryAccess, Tokens.DictionaryAccess, dictionaryAccess.Owner, owner, null,
            MemberAccessOperationSemanticFlags.Implicit | MemberAccessOperationSemanticFlags.DefaultMember | MemberAccessOperationSemanticFlags.DictionaryAccess
                | (isRecursive ? MemberAccessOperationSemanticFlags.Recursive : 0),
            assumedBefore, result);
        return result;
    }

    private RuntimeSemanticsEvaluationResult CallThroughDictionary(
        IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, DictionaryAccessExpressionNode dictionaryAccess, VBTypedValue owner,
        out bool isRecursive)
    {
        isRecursive = false;
        while (owner is VBVariantValue { TypedValue: { } wrapped })
        {
            owner = wrapped;
        }

        if (owner is not VBObjectValue objectValue)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectRequired, expression.SourceLocation, "A dictionary access is a call of the default member of an object."));
        }

        if (objectValue.IsNothing())
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, expression.SourceLocation, Exceptions.VBMemberAccess_ObjectVariableNotSet_Verbose));
        }

        // owner!member is always sugar for a call through owner's default member (MS-VBAL §5.6.14), with the name of the member as its argument -
        // never a plain read. An object that has no default member to bind the call to does not support it: error 438.
        if (TryResolveDefaultMember(session, context, dictionaryAccess.Owner, objectValue) is not { } defaultMember)
        {
            return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.ObjectDoesntSupportThisPropertyOrMethod, expression.SourceLocation,
                    "The object has no default member to call with the name of the member."));
        }

        var name = AccessedNameOf(dictionaryAccess);

        // MS-VBAL §5.6.14: the access is the index expression of the owner given the name as its argument, so a default member that takes no parameters is
        // called with none, and the name given to what it returns (§5.6.13).
        if (ReturnsToBeIndexed(defaultMember.Member, name) && (dictionaryAccess.Owner ?? context.EnclosingWithTargetExpression) is { } callee)
        {
            var index = new IndexExpressionNode(dictionaryAccess.Identity, dictionaryAccess.SourceLocation, callee, name);
            return CallDefaultMember(session, context, expression, index, objectValue, out isRecursive);
        }

        return InvokeProcedure(session, context, defaultMember.Member, name, defaultMember.Receiver, call: expression);
    }

    /// <summary>
    /// The argument of the call a dictionary access is (MS-VBAL §5.6.14): the name after the bang, a String literal, made once for the access, which compiled
    /// code calls the default member with too (<c>ProcedureAnalysis.LibraryMemberCallOf</c>, <c>ProcedureAnalysis.DefaultCallOf</c>).
    /// </summary>
    internal ImmutableArray<ExpressionNode> AccessedNameOf(DictionaryAccessExpressionNode dictionaryAccess)
        => _accessedNames.GetOrAdd(dictionaryAccess, static access =>
            [new LiteralExpressionNode(access.Member.Identity, access.Member.SourceLocation, new VBStringValue(access.Member.IdentifierName))]);

    // the argument of the call each dictionary access is, made once for the access: a call site is known by its list of arguments (MappedArguments).
    private readonly ConcurrentDictionary<DictionaryAccessExpressionNode, ImmutableArray<ExpressionNode>> _accessedNames = new(ReferenceEqualityComparer.Instance);

    private RuntimeSemanticsEvaluationResult EvaluateTypeOfIs(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression, TypeOfIsExpressionNode typeOfIs)
    {
        var operandResult = Evaluate(session, typeOfIs.Operand, context);
        if (!operandResult.IsSuccess)
        {
            return operandResult;
        }

        if (NotAnObject(operandResult, expression) is { } notAnObject)
        {
            return notAnObject;
        }

        if (TryGetQualifiedTypeName(typeOfIs.TypeExpression) is not var (qualifier, typeName) || typeName is null)
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // "The value type of <expression> is any class and <type-expression> specifies the type Object."
        if (qualifier is null && string.Equals(typeName, VBTypeNames.VBObject, StringComparison.OrdinalIgnoreCase))
        {
            return RuntimeSemanticsEvaluationResult.Success(new VBBooleanValue(true));
        }

        // a user-defined type or an enumeration is a type no object is (MS-VBA: False, Excel-verified); a name that binds no type is a compile error.
        var targetResult = VBProjectSymbol.ResolveQualifiedType(
            session.Symbols.Resolver, qualifier, typeName, context.Scope,
            ProjectVisibility.Instance, ProjectVisibility.ProjectOf(session.Symbols, context.Scope));
        return targetResult.Symbol switch
        {
            VBClassModuleSymbol targetClass => IsOfClass(session, operandResult, targetClass, expression),
            VBUserDefinedTypeMemberSymbol or VBEnumMemberSymbol => RuntimeSemanticsEvaluationResult.Success(new VBBooleanValue(false)),
            _ => RuntimeSemanticsEvaluationResult.InternalError(),
        };
    }

    // MS-VBAL §5.6.7: "If the value type of <expression> is Nothing, runtime error 91 (Object variable or With block variable not set) is raised" (MS-VBA
    // does, whatever the type, Excel-verified); a value that is no object - a Variant holding a number, a record - is no instance of any type: False. Null
    // when the operand is an object that is something. Variant is a declared type, not a value type (MS-VBAL §2.2): the value type of a Variant operand is
    // that of the data value it holds, so it is tested for the object it holds.
    private static RuntimeSemanticsEvaluationResult? NotAnObject(RuntimeSemanticsEvaluationResult operandResult, ExpressionNode expression)
    {
        if (TestedObject(operandResult) is not { } objectValue)
        {
            return RuntimeSemanticsEvaluationResult.Success(new VBBooleanValue(false));
        }

        return objectValue.IsNothing()
            ? RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectVariableOrWithBlockVariableNotSet, expression.SourceLocation,
                Exceptions.VBTypeOf_ObjectVariableNotSet_Verbose))
            : null;
    }

    // whether the object an operand evaluated to is an instance of a class that is, or implements, the class tested against: a value that is no object is not,
    // and Nothing is error 91.
    private static RuntimeSemanticsEvaluationResult IsOfClass(
        IRuntimeSession session, RuntimeSemanticsEvaluationResult operandResult, VBClassModuleSymbol targetClass, ExpressionNode expression)
    {
        if (NotAnObject(operandResult, expression) is { } notAnObject)
        {
            return notAnObject;
        }

        return IsInstanceOf(session, TestedObject(operandResult)!.Value, targetClass) is { } isOf
            ? RuntimeSemanticsEvaluationResult.Success(new VBBooleanValue(isOf))
            : RuntimeSemanticsEvaluationResult.InternalError();
    }

    // the object an operand of TypeOf evaluated to, or that the Variant it evaluated to holds: none, of a value that is no object.
    private static VBObjectValue? TestedObject(RuntimeSemanticsEvaluationResult operandResult)
    {
        var value = operandResult.Result;
        while (value is VBVariantValue { TypedValue: var held })
        {
            value = held;
        }

        return value as VBObjectValue;
    }

    /// <summary>
    /// Whether the object <paramref name="instance"/>, which is something, is an instance of a class that is, or implements, <paramref name="targetClass"/>
    /// (MS-VBAL §5.6.7): what <c>TypeOf</c> evaluates to, once its operand is known to be an object that is not <c>Nothing</c>, and what a Set-coercion to the
    /// class asks (MS-VBAL §5.5.2.2.1). A form is also of the form class of its library: a VB6 form is a <c>VB.Form</c>.
    /// </summary>
    /// <param name="session">The session the object is in.</param>
    /// <param name="instance">The reference to the object.</param>
    /// <param name="targetClass">The class tested against.</param>
    /// <returns><see langword="null"/> when the session knows no such object.</returns>
    internal static bool? IsInstanceOf(IRuntimeSession session, VBRuntimeObjectId instance, VBClassModuleSymbol targetClass)
    {
        // an object whose class is the class tested against, a module of the program, is one, with nothing to ask a server.
        var isLive = session.Symbols.TryGetInstance(instance, out var held);
        if (isLive && ReferenceEquals(held!.ClassModule, targetClass) && ClassTraits.Of(held).IsVbaCode)
        {
            return true;
        }

        // an object of a server is what it answers to (QueryInterface): a form's control is the extender it is wrapped in too - `TypeOf Label1 Is MSForms.Control`,
        // which is how MVVM's BindingManager tells a control - and that is no class its class implements.
        var isOf = Execution.External.Automation.ServerObjects.IsInstanceOf(session, instance, targetClass);
        if (!isLive)
        {
            return isOf;
        }

        isOf ??= IsOrImplements(
            VBClassType.FromClassModule(Execution.External.Automation.ServerObjects.ClassOf(session, instance, held!.ClassModule)), targetClass);

        // a form is of its library's form class whether or not its form is made: no server holds it until then.
        return isOf.Value || ClassTraits.Of(held!).IsForm && IsOfALibraryClassOfItsForm(session, held!.ClassModule, targetClass);
    }

    private static bool IsOfALibraryClassOfItsForm(IRuntimeSession session, VBClassModuleSymbol form, VBClassModuleSymbol target)
        => Execution.External.Forms.SessionForms.Of(session).LibraryClassesOf(form, session.Symbols.Resolver)
            .Any(formClass => IsOrImplements(VBClassType.FromClassModule(formClass), target));

    // whether the class is the target, or implements it, itself or through an interface that does. The walk ends even when the Implements go round: the type
    // of a class module holds each interface once (VBClassType.FromClassModule).
    // Uri.Equals/GetHashCode ignore the fragment, where a Symbol's own identity lives - AbsoluteUri
    // string comparison is the safe accessor here, the same as everywhere else in the codebase that
    // compares two symbols' Uris for identity (see RuntimeSession.CreateInstance's own field filter).
    private static bool IsOrImplements(VBClassType type, VBClassModuleSymbol target)
    {
        if (type.Symbol.Uri.AbsoluteUri == target.Uri.AbsoluteUri)
        {
            return true;
        }

        foreach (var supertype in type.Supertypes)
        {
            if (supertype is VBClassType implemented && IsOrImplements(implemented, target))
            {
                return true;
            }
        }

        return false;
    }

    // New Project.ClassName (MS-VBAL 5.6.4's type binding context) arrives as a MemberAccessExpressionNode
    // - Owner is the project qualifier, Member the class name - the same shape TypeOf...Is's TypeExpression
    // uses. A deeper/other shape isn't modeled - defer rather than misreport, same as the static evaluator.
    private static (string? Qualifier, string? TypeName)? TryGetQualifiedTypeName(ExpressionNode typeExpression)
        => typeExpression switch
        {
            SimpleNameExpressionNode simple => (null, simple.IdentifierName),
            MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner, Member: { } member } => (owner.IdentifierName, member.IdentifierName),
            _ => (null, null),
        };
}
