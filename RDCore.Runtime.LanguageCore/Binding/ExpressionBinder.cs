using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Declarations;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections.Immutable;
using RDCore.Runtime.LanguageCore.Plans;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Binding;

public sealed record class BoundExpression(SyntaxNodeId Node, StaticSemanticsEvaluationResult Result, OperationPlan? Plan)
{
    public VBType? DeclaredType => Result.Result;

    public VBCompileErrorInfo? Error => Result.ErrorInfo;
}

// one binding at a time: not thread-safe.
public sealed class ExpressionBindings
{
    private readonly Dictionary<SyntaxNodeId, BoundExpression> _bound = [];

    // what each expression bound to, and its bound tree, by the expression itself: an expression made of another (the call of a member an assignment writes
    // through, the access of a default member) has the Identity of the one it was made of, and is not that one.
    private readonly Dictionary<ExpressionNode, BoundExpression> _results = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ExpressionNode, BoundNode> _nodes = new(ReferenceEqualityComparer.Instance);

    // whether each expression asked of is a constant expression: what is constant does not depend on where in the procedure it is written, and a call is
    // asked of after its argument, which it is not asked of again.
    private readonly Dictionary<ExpressionNode, bool> _constant = new(ReferenceEqualityComparer.Instance);

    public FrameLayout? Frame { get; init; }

    public IReadOnlyDictionary<SyntaxNodeId, BoundExpression> Bound => _bound;

    public BoundExpression? this[SyntaxNodeId node] => _bound.GetValueOrDefault(node);

    public BoundNode? NodeOf(ExpressionNode expression) => _nodes.GetValueOrDefault(expression);

    internal void Record(StaticEvaluationContext context, ExpressionNode expression, StaticSemanticsEvaluationResult result)
    {
        var plan = PlanOf(expression);
        var bound = new BoundExpression(expression.Identity, result, plan);
        _bound[expression.Identity] = bound;
        _results[expression] = bound;
        _nodes[expression] = NodeFor(context, expression, result, plan);
    }

    // the declared type of a call that is not the one its procedure declares: Abs, Int and Fix of a number are of its type (ArgumentTypedFunctions).
    private static VBType? ResultTypeOf(Symbol procedure, StaticSemanticsEvaluationResult result)
        => result.Result is VBNumericType typed && ArgumentTypedFunctions.IsTypedByItsArgument(procedure) ? typed : null;

    private static BoundBinary OperationOf(
        StaticEvaluationContext context, VBBinaryOperatorExpressionNode operation, OperationPlan? plan, BoundNode left, BoundNode right)
    {
        var (order, ahead) = OperandOrders.Of(operation.Token, plan, left, right, context.EnclosingWithTargetType);
        return new BoundBinary(operation, plan, left, right) { Order = order, Ahead = ahead };
    }

    private BoundCall CallOf(StaticEvaluationContext context, VBTypeMemberSymbol procedure, IndexExpressionNode call, StaticSemanticsEvaluationResult result)
    {
        return new BoundCall(call, procedure, BoundArgumentsOf(procedure, call))
        {
            ResultType = ResultTypeOf(procedure, result),
            IsAConstantExpression = ConstantExpressionStaticSemantics.IsConstantExpression(context.Resolver, context.Scope.Uri, call, _constant),
            IsGivenAVariant = call.Arguments is [var only] && ArgumentTypedFunctions.IsTypedByItsArgument(procedure)
                && IsAVariant(NodeOf(only is NamedArgumentNode named ? named.Value : only)),
        };
    }

    // MS-VBAL §5.2.3.2
    // an untyped Const has no declared type here, and so neither has an operation of one: it is a Variant only if an operand of it is. Anything else whose
    // type is not known is one, as a variable nothing declares is.
    private bool IsAVariant(BoundNode? node) => node is null || DeclaredTypeOf(node.Expression) switch
    {
        VBVariantType => true,
        null or VBUnknownType => node switch
        {
            BoundName { Symbol: VBConstantMemberSymbol or VBLocalConstantSymbol } => false,
            BoundQualifiedName { Member: VBConstantMemberSymbol } => false,
            BoundUnary unary => IsAVariant(unary.Operand),
            BoundBinary binary => IsAVariant(binary.Left) || IsAVariant(binary.Right),
            _ => true,
        },
        _ => false,
    };

    // an operand is recorded before the expression that has it, so its node is there to build this one from. An expression that is a compile error is bound
    // to the error and to what it is late-bound, its run-time counterpart.
    private BoundNode NodeFor(StaticEvaluationContext context, ExpressionNode expression, StaticSemanticsEvaluationResult result, OperationPlan? plan)
        => result.ErrorInfo is { } error ? new BoundError(expression, error, ShapeOf(context, expression, result, plan)) : ShapeOf(context, expression, result, plan);

    // the node of an expression, by its shape and what its names resolve to. What resolves to nothing the binder can bind is bound late.
    private BoundNode ShapeOf(StaticEvaluationContext context, ExpressionNode expression, StaticSemanticsEvaluationResult result, OperationPlan? plan)
        => expression switch
        {
            LiteralExpressionNode literal => new BoundLiteral(literal),

            // the name is resolved as the evaluation resolves it, from the same scope: the binding is the resolution, made once. A variable is read; what
            // anything else a name resolves to evaluates to is the symbol's to say.
            SimpleNameExpressionNode name when context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol is { } symbol
                => IsVariable(symbol)
                    ? new BoundVariable(name, symbol, Frame is { } frame && frame.TryGetSlot(symbol, out var slot) ? slot : null,
                        symbol.GetProperty(SymbolProperties.AutoInstantiated))
                    : new BoundName(name, symbol),

            // Me is a reserved word, never a simple name, but the implicit parameter it is really is named Me: resolved as the evaluation resolves it.
            InstanceExpressionNode instance when context.Resolver.ResolveValue(Tokens.Me, ScopeKind.Local, context.Scope.Uri).Symbol is { } me
                => new BoundInstance(instance, me, Frame is { } frame && frame.TryGetSlot(me, out var slot) ? slot : null),

            // an operation of operands bound late has no plan: their declared types are not known.
            VBBinaryOperatorExpressionNode binary => OperationOf(context, binary, plan, ChildNode(binary.Left), ChildNode(binary.Right)),

            VBUnaryOperatorExpressionNode unary => new BoundUnary(unary, plan, ChildNode(unary.Operand),
                unary.Token is Tokens.NegationOp && ConstantExpressionStaticSemantics.IsConstantExpression(context.Resolver, context.Scope.Uri, unary.Operand, _constant)),

            // a call by the bare name of a procedure, resolved as the evaluation resolves it.
            IndexExpressionNode { Callee: SimpleNameExpressionNode callee } index
                when context.Resolver.ResolveValue(callee, ScopeKind.Local, context.Scope.Uri).Symbol is
                    VBTypeMemberSymbol procedure and (VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
                => CallOf(context, procedure, index, result),

            // MS-VBAL §5.6.12: a member of a project or a procedural module - `Constants.vbCrLf`, `Module1.Count` - is what the name means unqualified there,
            // and a member of an enumeration named by its type is a constant: neither is a member of a value. Classified and resolved as the evaluation does.
            MemberAccessExpressionNode { Owner: { } owner } access when QualifiedMemberOf(context, owner, access) is { } member
                => new BoundQualifiedName(access, member),

            // a call of a procedure of a project or a procedural module - `VBA.Len(s)` - is a call with the arguments, and no object to evaluate; anything
            // else such a name means is a value the arguments index.
            IndexExpressionNode { Callee: MemberAccessExpressionNode { Owner: { } owner } access } index
                when context.NamespaceOf(owner) is { } qualifier && NamespaceMemberOf(context, qualifier, access) is { } member
                => member is VBTypeMemberSymbol procedure and (VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol)
                    ? CallOf(context, procedure, index, result)
                    : new BoundIndex(index, new BoundQualifiedName(access, member), ArgumentNodes(index)),

            // a member of an object declared as a class, read or called: resolved in the class, as the evaluation resolves it. A function that takes no
            // argument is not given what follows it in parentheses, which indexes what it returns: that is evaluated late-bound.
            MemberAccessExpressionNode { Owner: { } owner } access
                when OwnerOf(context, owner) is var (ownerNode, declared) && InvocableMember(context, declared, access.Member.IdentifierName) is { } member
                => new BoundMember(access, access, ownerNode, declared, member, null),

            // the class a TypeOf … Is tests against, by its name - bare, or qualified by its project - resolved as the evaluation resolves it.
            TypeOfIsExpressionNode typeOf
                when NodeOf(typeOf.Operand) is { } operand && QualifiedTypeName(typeOf.TypeExpression) is var (qualifier, typeName)
                    && VBProjectSymbol.ResolveQualifiedType(
                        context.Resolver, qualifier, typeName, context.Scope.Uri, ProjectVisibility.Instance, ProjectVisibility.ProjectOf(context.Scope))
                        .Symbol is VBClassModuleSymbol target
                => new BoundTypeOf(typeOf, operand, target),

            PrecompilerNameExpressionNode precompilerName => new BoundPrecompilerName(precompilerName),

            // the class a New expression creates an object of, as its declaration is now.
            NewExpressionNode newExpression when result.Result is VBClassType { Symbol: var snapshot }
                => new BoundNew(newExpression, VBProjectSymbol.ResolveClass(context.Resolver, snapshot) ?? snapshot),

            IndexExpressionNode { Callee: MemberAccessExpressionNode { Owner: { } owner } access } index
                when OwnerOf(context, owner) is var (ownerNode, declared) && InvocableMember(context, declared, access.Member.IdentifierName) is { } member
                    && !ReturnsToBeIndexed(member, index.Arguments)
                => new BoundMember(index, access, ownerNode, declared, member, index, BoundArgumentsOf(member, index)),

            // an element of an array, or a default member of an object, a variable holds: the variable is read through its node (a procedure, which the name
            // calls, is a BoundCall above).
            IndexExpressionNode { Callee: SimpleNameExpressionNode callee } index when NodeOf(callee) is BoundVariable variable
                => new BoundIndex(index, variable, ArgumentNodes(index)),

            // what any other value - a call's result, `F()(1)`, an element, `a(1)(2)` - is indexed by: the callee is evaluated as it is, then indexed.
            IndexExpressionNode { Callee: not (SimpleNameExpressionNode or MemberAccessExpressionNode) } index => new BoundIndex(index, ChildNode(index.Callee), ArgumentNodes(index)),

            // a member of any other value - an object declared Object or Variant (late-bound), a field of a record, what an element, a call or another member
            // is: the owner bound, the member found from the value each time. A name of a namespace or of an enumeration is
            // no owner of the kind, whether or not the member is found in it.
            MemberAccessExpressionNode { Owner: { } owner } access when !IsQualifier(context, owner)
                => new BoundMember(access, access, ChildNode(owner), null, null, null) { IsLateBound = IsDeclaredObjectOrVariant(context, owner) },

            IndexExpressionNode { Callee: MemberAccessExpressionNode { Owner: { } owner } access } index
                when context.NamespaceOf(owner) is null
                => new BoundMember(index, access, ChildNode(owner), null, null, index)
                {
                    IsLateBound = IsDeclaredObjectOrVariant(context, owner),
                    Subscripts = ArgumentNodes(index),
                },

            // a member of the target of the enclosing With block (MS-VBAL §5.6.15), declared as a class: the object is the block's, not an expression's.
            MemberAccessExpressionNode { Owner: null } access
                when WithTargetOf(context) is { } declared && InvocableMember(context, declared, access.Member.IdentifierName) is { } member
                => new BoundMember(access, access, null, declared, member, null),

            IndexExpressionNode { Callee: MemberAccessExpressionNode { Owner: null } access } index
                when WithTargetOf(context) is { } declared && InvocableMember(context, declared, access.Member.IdentifierName) is { } member
                    && !ReturnsToBeIndexed(member, index.Arguments)
                => new BoundMember(index, access, null, declared, member, index, BoundArgumentsOf(member, index)),

            // a member of the target of a With block declared as anything else: the object is the block's, the member found from it.
            MemberAccessExpressionNode { Owner: null } access
                => new BoundMember(access, access, null, null, null, null) { IsLateBound = IsDeclaredObjectOrVariant(context, null) },

            IndexExpressionNode { Callee: MemberAccessExpressionNode { Owner: null } access } index
                => new BoundMember(index, access, null, null, null, index)
                {
                    IsLateBound = IsDeclaredObjectOrVariant(context, null),
                    Subscripts = ArgumentNodes(index),
                },

            // the special forms and the dictionary access: their operands are bound, and what those evaluate to is the evaluation's to bound, gather or
            // look up, each time.
            ArrayBoundExpressionNode arrayBound
                => new BoundArrayBound(arrayBound, ChildNode(arrayBound.Array), arrayBound.Dimension is { } dimension ? ChildNode(dimension) : null),

            ArrayExpressionNode array => new BoundArray(array, [.. array.Elements.Select(ChildNode)]),

            DictionaryAccessExpressionNode dictionary => new BoundDictionaryAccess(dictionary, dictionary.Owner is { } owner ? ChildNode(owner) : null),

            // ByVal flags how an argument is passed - as a value, never aliased - and evaluates to its operand.
            ByValArgumentExpressionNode byVal => ChildNode(byVal.Operand),

            _ => new BoundLate(expression),
        };

    // whether the owner of a member - the expression written before the dot, or the target of the enclosing With block - is declared Object or Variant: what
    // the member returns is then a Variant, whatever it declares (BoundMember.IsLateBound).
    private static bool IsDeclaredObjectOrVariant(StaticEvaluationContext context, ExpressionNode? owner)
        => (owner is null ? context.EnclosingWithTargetType
            : ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, owner).Result) is VBObjectType or VBVariantType;

    // what a qualified name means when its owner is a namespace - the member of the namespace, and nothing else when it has none - or an enumeration, which
    // the evaluation asks in that order.
    private static Symbol? QualifiedMemberOf(StaticEvaluationContext context, ExpressionNode owner, MemberAccessExpressionNode access)
        => context.NamespaceOf(owner) is { } qualifier
            ? NamespaceMemberOf(context, qualifier, access)
            : EnumerationOf(context, owner)?.Members.FirstOrDefault(member
                => string.Equals(member.Name, access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase));

    // the member of a namespace a qualified name refers to, when it refers to one that is no namespace itself.
    private static Symbol? NamespaceMemberOf(StaticEvaluationContext context, Symbol qualifier, MemberAccessExpressionNode access)
        => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol is { } member && !NamespaceExpressions.IsNamespace(member)
            ? member
            : null;

    // the enumeration an expression names - `Mode`, or `Widgets.Mode` - classified by what the name resolves to.
    private static VBEnumType? EnumerationOf(StaticEvaluationContext context, ExpressionNode owner)
        => NameClassificationStaticSemantics.EnumerationOf(context, owner);

    // the name of a class a type expression is - bare, or qualified by its project - as New and TypeOf … Is name it.
    private static (string? Qualifier, string TypeName)? QualifiedTypeName(ExpressionNode typeExpression) => typeExpression switch
    {
        SimpleNameExpressionNode simple => (null, simple.IdentifierName),
        MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner, Member: { } member } => (owner.IdentifierName, member.IdentifierName),
        _ => null,
    };

    // the node of an operand a structural node evaluates as it is: one that is not bound is bound late, on its own.
    private BoundNode ChildNode(ExpressionNode operand) => NodeOf(operand) ?? new BoundLate(operand);

    // the arguments of an index expression, each the node of its expression; a named or an omitted one has no value of its own to be bound, and is late.
    private ImmutableArray<BoundNode> ArgumentNodes(IndexExpressionNode index) => [.. index.Arguments.Select(ChildNode)];

    // the bound node of the expression an object is reached through, and the class it is declared as, when it is declared as one: the class's declaration as
    // it is now, which a type built before it was complete only has a snapshot of (MemberAccessExpressionStaticSemantics reads its members the same way).
    private (BoundNode Node, VBClassModuleSymbol Declared)? OwnerOf(StaticEvaluationContext context, ExpressionNode owner)
        => NodeOf(owner) is { } node && DeclaredTypeOf(owner) is VBClassType { Symbol: var snapshot }
            ? (node, VBProjectSymbol.ResolveClass(context.Resolver, snapshot) ?? snapshot)
            : null;

    // whether an owner names a namespace or an enumeration, which the evaluation classifies it as before it evaluates any owner as a value.
    private static bool IsQualifier(StaticEvaluationContext context, ExpressionNode owner)
        => context.NamespaceOf(owner) is not null || EnumerationOf(context, owner) is not null;

    // the class the target of the enclosing With block is declared as, when it is declared as one, as its declaration is now.
    private static VBClassModuleSymbol? WithTargetOf(StaticEvaluationContext context)
        => context.EnclosingWithTargetType is VBClassType { Symbol: var snapshot } ? VBProjectSymbol.ResolveClass(context.Resolver, snapshot) ?? snapshot : null;

    // the member of a class a qualified name reads or calls: a Sub, a Function or a Property Get - not a Property Let or Set, which an assignment invokes -
    // or, when there is none of the name, a public variable, which is the storage of the object and is read.
    // Code of another project calls no Friend member of the class (ProjectVisibility.MembersSeenFrom).
    private static VBTypeMemberSymbol? InvocableMember(StaticEvaluationContext context, VBClassModuleSymbol declared, string name)
    {
        var named = ProjectVisibility.MembersSeenFrom(declared.DefaultInterfaceMembers, declared, context.Scope)
            .Where(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return PropertyBinding.Invoked(named) ?? named.FirstOrDefault(candidate => candidate.Kind is SymbolKindExt.Field or SymbolKindExt.Variable);
    }

    // a Function or Property Get of an object that declares no parameter but its implicit Me, given arguments: they index what it returns.
    private static bool ReturnsToBeIndexed(VBTypeMemberSymbol member, ImmutableArray<ExpressionNode> arguments)
        => member is VBFunctionMemberSymbol or VBPropertyGetMemberSymbol && !arguments.IsDefaultOrEmpty && arguments is not [MissingArgumentNode]
            && MemberParameters.Of(member).All(parameter => parameter.IsImplicitMe);

    // how each argument of a call is passed, bound once: to the parameters of the procedure after its Me, if it has one - a member called
    // on an object is given that object, and one of the class named bare in its own code the current instance (MS-VBAL §5.6.10).
    private ImmutableArray<BoundArgument>? BoundArgumentsOf(VBTypeMemberSymbol procedure, IndexExpressionNode call)
    {
        if (procedure is not (VBProcedureMemberSymbol or VBReturningMemberSymbol))
        {
            return null;
        }

        return ArgumentMapping.Bind(MemberParameters.WithoutMe(MemberParameters.Of(procedure)), call.Arguments, NodeOf, DeclaredTypeOf);
    }

    // a parameter, a variable or a field, which a name reads the value of: no procedure, which it calls, nor a constant or an enumeration member, which have
    // a value and no storage.
    internal static bool IsVariable(Symbol symbol)
        => symbol is ITypedSymbol && symbol.Kind is SymbolKindExt.Variable or SymbolKindExt.Field
            && symbol is not (VBProcedureMemberSymbol or VBFunctionMemberSymbol or VBPropertyGetMemberSymbol or VBLocalConstantSymbol or VBConstantMemberSymbol);

    // the plan of an operation, for the declared types of its operands as the operator is given them (an Enum is a Long, a LongPtr what it is an alias of).
    private OperationPlan? PlanOf(ExpressionNode expression) => expression switch
    {
        VBBinaryOperatorExpressionNode binary when DeclaredTypeOf(binary.Left) is { } left && DeclaredTypeOf(binary.Right) is { } right
            => OperationPlanner.ForDeclared(binary.Token,
                ExpressionStaticSemanticsEvaluator.AsOperand(left), ExpressionStaticSemanticsEvaluator.AsOperand(right)),

        // a pair of parentheses is a conversion, not an operation with a table of effective types.
        VBUnaryOperatorExpressionNode unary when unary.Token is Tokens.NegationOp or Tokens.LogicalNotOp && DeclaredTypeOf(unary.Operand) is { } operand
            => OperationPlanner.ForDeclared(unary.Token, ExpressionStaticSemanticsEvaluator.AsOperand(operand)),

        _ => null,
    };

    private VBType? DeclaredTypeOf(ExpressionNode operand) => _results.GetValueOrDefault(operand)?.DeclaredType;
}

public sealed record class BoundAssignment(ExpressionBindings Expressions, ConversionPlan? Conversion);

public static class ExpressionBinder
{
    public static ExpressionBindings Bind(StaticEvaluationContext context, ExpressionNode expression, FrameLayout? frame = null)
    {
        var bindings = new ExpressionBindings { Frame = frame };
        ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = bindings }, expression);
        return bindings;
    }

    public static BoundAssignment BindAssignment(StaticEvaluationContext context, AssignmentStatementNode assignment)
    {
        var bindings = new ExpressionBindings();
        var bindingContext = context with { Facts = null, Bindings = bindings };
        var target = ExpressionStaticSemanticsEvaluator.Evaluate(bindingContext, assignment.Target);
        var value = ExpressionStaticSemanticsEvaluator.Evaluate(bindingContext, assignment.Value);

        var conversion = assignment.Kind is AssignmentKind.ImplicitLet or AssignmentKind.ExplicitLet
            && target is { IsSuccess: true, Result: { } targetType and not VBUnknownType }
            && value is { IsSuccess: true, Result: { } valueType }
                ? ConversionPlanner.ForDeclared(valueType, targetType)
                : null;

        return new BoundAssignment(bindings, conversion);
    }
}
