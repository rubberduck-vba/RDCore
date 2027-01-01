using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Instructions;
using RDCore.Runtime.LanguageCore.Static;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.AST.Statements;
using RDCore.Runtime.LanguageCore.Symbols;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;
using System.Collections.Frozen;

namespace RDCore.Runtime.LanguageCore.Flow;

/// <summary>
/// The places of a procedure that give the program an address of the session's own, which native code in the process that runs the program cannot use: a
/// call of the VBA library's <c>VarPtr</c>, <c>StrPtr</c> or <c>ObjPtr</c>, bound by symbol; a call of a <c>Declare</c> that gives the address of an array
/// variable (<see cref="GivesArrayAddress"/>); an <c>AddressOf</c>, the address of a stub of the session's, which native code would call into; and an
/// <c>LSet</c> of a record whose source holds an object anywhere, which copies the address of the object's interface.
/// </summary>
public static class SessionAddressSites
{
    // the functions, by the key their symbols are stamped with: a procedure of the project of the same name is not one.
    private static readonly FrozenSet<string> Functions = new[]
    {
        StdLibSymbolReader.ExternalTargetOf(typeof(IStdHiddenModule), nameof(IStdHiddenModule.VarPtr)),
        StdLibSymbolReader.ExternalTargetOf(typeof(IStdHiddenModule), nameof(IStdHiddenModule.StrPtr)),
        StdLibSymbolReader.ExternalTargetOf(typeof(IStdHiddenModule), nameof(IStdHiddenModule.ObjPtr)),
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> Names
        = new[] { nameof(IStdHiddenModule.VarPtr), nameof(IStdHiddenModule.StrPtr), nameof(IStdHiddenModule.ObjPtr) }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="member"/> is the <c>Declare</c> programs name <c>ArrPtr</c>: <c>VarPtr</c> of one of the Visual Basic runtimes, under any
    /// name, a function that returns a <c>LongPtr</c>, a <c>LongLong</c> or a <c>Long</c>, with an array as its one
    /// parameter. It gives the address of the array variable, which is the session's to give: no library is loaded.
    /// </summary>
    /// <param name="member">The member a call is bound to.</param>
    public static bool GivesArrayAddress(VBTypeMemberSymbol member)
        => member is VBExternalFunctionMemberSymbol { ResolvedType: VBLongPtrType_x64 or VBLongPtrType_x86 or VBLongLongType or VBLongType }
            && ExecutionTarget.Of(member) is { Library: "vbe7" or "vbe6" or "msvbvm60" or "msvbvm50" }
            && ExecutionTarget.EntryPointOf(member) is nameof(IStdHiddenModule.VarPtr)
            && MemberParameters.Of(member) is [{ ResolvedType: VBArrayType } and not ParamArrayParameterSymbol];

    /// <summary>
    /// What the first such place of the procedure is: the function's name, <c>AddressOf</c> or <c>LSet</c>; <see langword="null"/> where it has none.
    /// </summary>
    /// <param name="instructions">The procedure's lowered body.</param>
    /// <param name="context">
    /// The procedure's scope, as the static pass evaluates in it; <see langword="null"/> where it is not known, which counts every <c>LSet</c> and every name
    /// of the three functions as such a place, and no call of a <c>Declare</c>, whose name says nothing.
    /// </param>
    public static string? FirstIn(InstructionList instructions, StaticEvaluationContext? context) => FirstIn(instructions, context, unimagedOnly: false);

    /// <summary>
    /// What the first place of the procedure is that gives an address (<see cref="FirstIn(InstructionList, StaticEvaluationContext?)"/>) of memory that
    /// address mode keeps no image of in native memory: every such place but a <c>StrPtr</c>, and a <c>VarPtr</c> of a variable, an element or a field of a
    /// fixed-width type, a <c>String</c>, or a record of only those and of arrays of them, dynamic or not, and the address of an array variable of those.
    /// A program with no such place may run its trusted libraries in its own process.
    /// </summary>
    /// <param name="instructions">The procedure's lowered body.</param>
    /// <param name="context">
    /// The procedure's scope, as the static pass evaluates in it; <see langword="null"/> where it is not known, which counts every place
    /// <see cref="FirstIn(InstructionList, StaticEvaluationContext?)"/> counts.
    /// </param>
    /// <returns>The function's name, <c>AddressOf</c> or <c>LSet</c>; <see langword="null"/> where the procedure has none.</returns>
    public static string? FirstUnimagedIn(InstructionList instructions, StaticEvaluationContext? context)
        => FirstIn(instructions, context, unimagedOnly: true);

    private static string? FirstIn(InstructionList instructions, StaticEvaluationContext? context, bool unimagedOnly)
    {
        foreach (var instruction in instructions.Items)
        {
            if (instruction.Node is not { } statement)
            {
                continue;
            }

            var at = context is { } known && WithTargetOf(instructions, instruction) is { } withTarget
                ? known with
                {
                    EnclosingWithTargetType = ExpressionStaticSemanticsEvaluator.EvaluateReceiver(
                        known with { Facts = null, Bindings = null }, withTarget).Result,
                }
                : context;
            if (statement is AssignmentStatementNode { Kind: AssignmentKind.LSet } assignment && (at is not { } scoped || CopiesAnAddress(scoped, assignment)))
            {
                return "LSet";
            }

            // a call that is imaged is not a place; the name of its function, visited after the call, is skipped with it.
            HashSet<SyntaxNode>? imaged = null;
            foreach (var node in FlowSymbols.ExpressionsOf(statement))
            {
                if (imaged?.Contains(node) == true)
                {
                    continue;
                }

                if (unimagedOnly && at is { } scope && node is IndexExpressionNode { Arguments: [var argument], Callee: var callee }
                    && FunctionOf(at, callee) is var called
                    && (called is nameof(IStdHiddenModule.StrPtr) || called is nameof(IStdHiddenModule.VarPtr) && IsImaged(scope, argument)))
                {
                    (imaged ??= new(ReferenceEqualityComparer.Instance)).Add(callee);
                    continue;
                }

                if (ArrayAddressIn(at, node) is var (declared, array))
                {
                    if (unimagedOnly && at is { } within && IsImaged(within, array))
                    {
                        continue;
                    }

                    return declared;
                }

                if (FunctionOf(at, node) is { } function)
                {
                    return function;
                }
            }
        }

        return null;
    }

    // the call of a Declare that gives the address of an array variable (GivesArrayAddress): the name it is declared with, and the array it is given, as the
    // expression that names it (`a()` is `a`, MS-VBAL §5.6.13.1). None for any other node, and where there is no scope to bind the name in.
    private static (string Name, ExpressionNode Array)? ArrayAddressIn(StaticEvaluationContext? context, SyntaxNode node)
    {
        if (context is not { } scope || node is not IndexExpressionNode { Arguments: [var argument], Callee: var callee })
        {
            return null;
        }

        var called = callee switch
        {
            SimpleNameExpressionNode name => scope.Resolver.ResolveValue(name, ScopeKind.Local, scope.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when scope.NamespaceOf(owner) is { } module
                => scope.Resolver.ResolveMember(module, access.Member, scope.Scope.Uri).Symbol,
            _ => null,
        };
        if (called is not VBTypeMemberSymbol member || !GivesArrayAddress(member))
        {
            return null;
        }

        var given = argument is NamedArgumentNode named ? named.Value : argument;
        return (member.Name, given is IndexExpressionNode whole && IndexExpressionNode.IsEmptyArgumentList(whole.Arguments) ? whole.Callee : given);
    }

    // whether address mode keeps the image of what an argument of VarPtr is: a fixed-width intrinsic, a String, an array of those, a record of those.
    private static bool IsImaged(StaticEvaluationContext context, ExpressionNode argument)
        => argument is not NamedArgumentNode
            && !HoldsUnimaged(
                context.Resolver, ExpressionStaticSemanticsEvaluator.Evaluate(context with { Facts = null, Bindings = null }, argument).Result, []);

    private static bool HoldsUnimaged(ISymbolResolver resolver, VBType? type, HashSet<VBUserDefinedType> seen) => type switch
    {
        VBArrayType array => HoldsUnimaged(resolver, array.ItemType, seen),
        VBUserDefinedType record => CurrentTypes.Of(resolver, record) is var current && seen.Add(current)
            && current.Fields().Any(field => HoldsUnimaged(resolver, field.ResolvedType, seen)),
        VBVariantType or VBObjectType or VBClassType or VBUnknownType or null => true,
        _ => false,
    };

    /// <summary>
    /// What the first such place of an expression is, such as a watch evaluated while the program waits: the function's name or <c>AddressOf</c>;
    /// <see langword="null"/> where it has none.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="context">
    /// The scope it is evaluated in; <see langword="null"/> where it is not known, which counts every name of the three functions.
    /// </param>
    public static string? FirstIn(ExpressionNode expression, StaticEvaluationContext? context)
        => FlowSymbols.ExpressionsOf(expression).Prepend(expression)
            .Select(node => FunctionOf(context, node) ?? ArrayAddressIn(context, node)?.Name).FirstOrDefault(name => name is not null);

    /// <summary>
    /// Whether a record of <paramref name="type"/> holds an object anywhere: a field, a field of a record field, or an element of a fixed-size array field.
    /// </summary>
    /// <param name="resolver">What the session's types are resolved by, as it has them now.</param>
    /// <param name="type">The record type.</param>
    public static bool HoldsAnObject(ISymbolResolver resolver, VBUserDefinedType type) => HoldsAnObject(resolver, type, []);

    private static bool HoldsAnObject(ISymbolResolver resolver, VBType? type, HashSet<VBUserDefinedType> seen) => type switch
    {
        VBObjectType or VBClassType => true,
        VBFixedSizeArrayType array => HoldsAnObject(resolver, array.ItemType, seen),
        VBUserDefinedType record => CurrentTypes.Of(resolver, record) is var current && seen.Add(current)
            && current.Fields().Any(field => HoldsAnObject(resolver, field.ResolvedType, seen)),
        _ => false,
    };

    /// <summary>
    /// Each name given whole to a call that <paramref name="statement"/> makes, or to the event it raises: a variable among them may be given to a parameter
    /// that takes its address. An argument in parentheses or written <c>ByVal</c> is a value, and names none.
    /// </summary>
    /// <param name="statement">The statement; <see langword="null"/> for none.</param>
    public static IEnumerable<SimpleNameExpressionNode> NamesGivenToCalls(StatementNode? statement)
        => statement is null ? [] : FlowSymbols.ExpressionsOf(statement).Prepend(statement)
            .SelectMany(node => (IEnumerable<SyntaxNode>)(node switch
            {
                IndexExpressionNode call => call.Arguments,
                CallStatementNode call => call.Arguments,
                KeywordStatementNode { Token: Tokens.RaiseEvent } raise => raise.Inputs.Skip(1),
                _ => [],
            }))
            .Select(argument => argument is NamedArgumentNode named ? named.Value : argument)
            .OfType<SimpleNameExpressionNode>();

    // an LSet into a record from a record that holds an object; a Variant on either side may hold a record when it runs, and is taken as one.
    private static bool CopiesAnAddress(StaticEvaluationContext context, AssignmentStatementNode assignment)
    {
        var evaluated = context with { Facts = null, Bindings = null };
        var target = ExpressionStaticSemanticsEvaluator.Evaluate(evaluated, assignment.Target).Result;
        var source = ExpressionStaticSemanticsEvaluator.Evaluate(evaluated, assignment.Value).Result;
        return target is VBUserDefinedType or VBVariantType or VBUnknownType or null
            && source switch
            {
                VBUserDefinedType record => HoldsAnObject(context.Resolver, record),
                VBVariantType or VBUnknownType or null => true,
                _ => false,
            };
    }

    // AddressOf, or the function a name or a qualified call names, where it is one of the three; the name is looked at first, and bound only where it
    // matches. A name that matches and is not bound, or has no scope to be bound in, counts as the function: what cannot be told apart is taken as one.
    private static string? FunctionOf(StaticEvaluationContext? context, SyntaxNode node)
    {
        // AddressOf gives the address of a stub of the session's, whatever it names, and needs no binding.
        if (node is AddressOfExpressionNode)
        {
            return "AddressOf";
        }

        var named = node switch
        {
            SimpleNameExpressionNode name => name.IdentifierName,
            IndexExpressionNode { Callee: MemberAccessExpressionNode access } => access.Member.IdentifierName,
            MemberAccessExpressionNode access => access.Member.IdentifierName,
            _ => null,
        };
        if (named is null || !Names.TryGetValue(named.Trim('[', ']'), out var function))
        {
            return null;
        }

        if (context is not { } scope)
        {
            return function;
        }

        var symbol = node switch
        {
            SimpleNameExpressionNode name => scope.Resolver.ResolveValue(name, ScopeKind.Local, scope.Scope.Uri).Symbol,
            IndexExpressionNode call => ExpressionBinder.Bind(scope, call).NodeOf(call) is BoundCall { Procedure: var procedure } ? procedure : null,
            MemberAccessExpressionNode access
                => ExpressionBinder.Bind(scope, access).NodeOf(access) is BoundQualifiedName { Member: var member } ? member : null,
            _ => null,
        };

        return symbol is null
            || StandardLibrary.IsLibraryMember(symbol) && symbol.GetProperty(SymbolProperties.ExternalTarget) is { } target && Functions.Contains(target)
            ? function
            : null;
    }

    // the expression of the innermost With block around the instruction, which a member written with no object before the dot is a member of.
    private static ExpressionNode? WithTargetOf(InstructionList instructions, Instruction instruction)
        => instruction.EnclosingWith is { } opener ? (instructions.Items[opener].Node as WithStatementNode)?.WithExpression : null;
}
