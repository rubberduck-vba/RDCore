using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections.Immutable;
using RDCore.SDK.Semantics;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.6.16.1
// MS-VBA refuses in a Const the calls §5.6.16.1 admits (Len, Abs, CLng), and so does RD-VBA; it admits Len and LenB of a constant expression in array bounds, and so does RD-VBA.
// a procedure's Const valued Len of a constant compiles in MS-VBA and crashes the host when it runs: RD-VBA compiles it to the length MS-VBAL gives it, and warns (RDC11021).
public static class ConstantExpressionStaticSemantics
{
    internal static IEnumerable<VBCompileErrorInfo> Evaluate(IReadOnlyList<VBTypeMemberSymbol> members, ISymbolResolver resolver, Symbol module)
    {
        var optionBase = module is VBModuleSymbol { Directives.Base: var moduleBase } ? moduleBase : 0;
        var isExplicit = module is VBModuleSymbol { Directives.Explicit: true };
        foreach (var member in members)
        {
            if (member is VBConstantMemberSymbol { Value: { } value }
                && (ValueError(resolver, member.ParentUri, value) ?? MisplacedNameError(resolver, member, value)
                    ?? CycleError(resolver, member, value)) is { } moduleError)
            {
                yield return moduleError;
            }

            foreach (var enumMember in EnumMembersWithAValue(resolver, member))
            {
                if (MisplacedNameError(resolver, enumMember, enumMember.DeclaredValue!.BaseValue!) is { } enumError)
                {
                    yield return enumError;
                }
            }

            foreach (var boundError in BoundErrors(resolver, member, optionBase))
            {
                yield return boundError;
            }

            // a field of a user-defined type that is an array is declared with bounds as a variable is (MS-VBA, observed in Excel).
            foreach (var field in member is VBUserDefinedTypeMemberSymbol { Members.IsDefault: false } userDefinedType ? userDefinedType.Members : [])
            {
                // MS-VBA bounds a field's arrays from 0, whatever the module's Option Base (RD-VBAL §5.2.1.2).
                foreach (var boundError in BoundErrors(resolver, field, optionBase: 0))
                {
                    yield return boundError;
                }
            }

            foreach (var local in MemberLocals.Of(member))
            {
                if (local is VBLocalConstantSymbol { Value: { } localValue }
                    && (ValueErrorOf(resolver, local, localValue) ?? LaterLocalError(resolver, local, localValue, isExplicit)
                        ?? CycleError(resolver, local, localValue)) is { } localError)
                {
                    yield return localError;
                }

                foreach (var boundError in BoundErrors(resolver, local, optionBase, isLocal: true, isExplicit))
                {
                    yield return boundError;
                }
            }
        }
    }

    // the members of an enumeration whose value is written: one without an expression carries its predecessor's (MS-VBAL §5.2.3.4), which is checked
    // there.
    public static IEnumerable<VBEnumConstMemberSymbol> EnumMembersWithAValue(ISymbolResolver resolver, Symbol member)
    {
        if (member is not VBEnumMemberSymbol { ResolvedType: VBEnumType enumeration })
        {
            yield break;
        }

        // the type lists a member that two #If branches write twice, and both are the one that is declared.
        foreach (var declared in enumeration.Members.Select(listed => Declared(resolver, listed)).OfType<VBEnumConstMemberSymbol>()
            .DistinctBy(declared => declared.Uri.AbsoluteUri))
        {
            if (declared.DeclaredValue is { BaseValue: not null, Offset: 0 })
            {
                yield return declared;
            }
        }
    }

    // the member an Enum's type lists, as it is declared: the type lists what every #If branch declares, and one of a branch that is not compiled is not.
    private static VBEnumConstMemberSymbol? Declared(ISymbolResolver resolver, Symbol listed)
        => resolver.ResolveValue(listed.Name, ScopeKind.Local, listed.ParentUri).Symbol is VBEnumConstMemberSymbol declared
            && declared.Uri.AbsoluteUri == listed.Uri.AbsoluteUri
                ? declared
                : null;

    /// <summary>
    /// Whether a constant expression of the module of <paramref name="scope"/>, written at <paramref name="place"/>, can name <paramref name="named"/>: it
    /// is declared above that place, or in another module (RD-VBAL §5.2.3.2; MS-VBA, observed in Excel).
    /// </summary>
    /// <param name="named">The constant or Enum member the expression names.</param>
    /// <param name="scope">The address of the declaration that holds the expression, or of what it is declared in.</param>
    /// <param name="place">Where the declaration that holds the expression is named.</param>
    public static bool IsDeclaredAbove(Symbol named, Uri scope, SourceRange place)
        // a library's is written in no document; the modules of one file (RD-VBAL §5.1) are each other's other modules.
        => named is not WorkspaceSymbol written || written.DocumentUri is null
            || written.AllDefinitions.Any(site => site.State != DefinitionState.Dead && site.SelectionRange.Start < place.Start)
            || !IsOfTheSameModule(named.Uri, scope);

    // an address starts with its project's root and the path of its module, whatever is declared there.
    private static bool IsOfTheSameModule(Uri left, Uri right)
        => SymbolUri.SameRoot(left, right) && string.Equals(SymbolUri.ModuleNameOf(left), SymbolUri.ModuleNameOf(right), StringComparison.Ordinal);

    private static bool IsDeclaredAbove(Symbol named, Symbol declaring)
        => declaring is not WorkspaceSymbol at || IsDeclaredAbove(named, at.Uri, at.PrimarySelectionRange);

    // a constant expression of a module's declaration - a Const's value, an Enum member's, an array's bound - names only the constants and Enum members
    // declared above it, or in another module: "Constant expression required", at the name (MS-VBA, observed in Excel). An Enum member's can't call a
    // function of the project nor name a variable of it either; MS-VBA calls a function of the member's own module a circular dependency, which RD-VBA
    // reports with this error. What a library declares is read from no document, and is not looked at.
    private static VBCompileErrorInfo? MisplacedNameError(ISymbolResolver resolver, Symbol declaring, ExpressionNode value)
    {
        foreach (var (named, at) in NamesOf(resolver, declaring.ParentUri, value))
        {
            var misplaced = named switch
            {
                VBConstantMemberSymbol or VBEnumConstMemberSymbol => !IsDeclaredAbove(named, declaring),
                VBFunctionMemberSymbol { DocumentUri: not null } or VBModuleFieldVariableMemberSymbol { DocumentUri: not null }
                    or VBInstanceFieldVariableMemberSymbol { DocumentUri: not null } => declaring is VBEnumConstMemberSymbol,
                _ => false,
            };
            if (misplaced && WrittenNameOf(resolver, declaring.ParentUri, at) is { } location)
            {
                return VBCompileErrorInfo.For(VBCompileErrorId.ConstantExpressionRequired, location, named.Name);
            }
        }

        return null;
    }

    // a Const or a bound of a procedure that names a Const of the procedure declared further down: "Variable not defined" under Option Explicit, and
    // "Constant expression required" without it (MS-VBA, observed in Excel). Where the name means a constant without the later one, nothing is
    // reported. A Const that names itself is CycleError's.
    private static VBCompileErrorInfo? LaterLocalError(ISymbolResolver resolver, Symbol declaring, ExpressionNode value, bool isExplicit)
    {
        foreach (var (named, at) in NamesOf(resolver, declaring.ParentUri, value))
        {
            if (at is SimpleNameExpressionNode && named.Uri.AbsoluteUri != declaring.Uri.AbsoluteUri && declaring is WorkspaceSymbol written
                && IsLaterLocal(resolver, named, declaring.ParentUri, written.PrimarySelectionRange))
            {
                return VBCompileErrorInfo.For(LaterLocalId(isExplicit), at.SourceLocation, named.Name);
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="named"/>, written at <paramref name="place"/> of a procedure, is a <c>Const</c> of the procedure declared further down
    /// that the name would not mean a constant without (RD-VBAL §5.2.3.2).
    /// </summary>
    /// <param name="resolver">The resolver.</param>
    /// <param name="named">What the name resolves to.</param>
    /// <param name="scope">The procedure.</param>
    /// <param name="place">Where it is written, or where the declaration that holds it is named.</param>
    public static bool IsLaterLocal(ISymbolResolver resolver, Symbol named, Uri scope, SourceRange place)
        => named is VBLocalConstantSymbol && !IsDeclaredAbove(named, scope, place)
            && resolver.ResolveValueWithout(named, scope).Symbol is not (VBConstantMemberSymbol or VBEnumConstMemberSymbol);

    /// <summary>
    /// The error of a name that <see cref="IsLaterLocal"/> says is a later <c>Const</c> (MS-VBA, observed in Excel).
    /// </summary>
    /// <param name="isExplicit">Whether the module has <c>Option Explicit</c>.</param>
    public static VBCompileErrorId LaterLocalId(bool isExplicit)
        => isExplicit ? VBCompileErrorId.VariableNotDefined : VBCompileErrorId.ConstantExpressionRequired;

    // where an offending name is written: the name itself, or `.B1` of `E.B1`. What a module qualifies (`Module1.K`) is not reported.
    private static SourceLocation? WrittenNameOf(ISymbolResolver resolver, Uri scope, ExpressionNode name) => name switch
    {
        SimpleNameExpressionNode => name.SourceLocation,
        MemberAccessExpressionNode { Owner: { } owner } access when resolver.NamespaceOf(owner, scope) is null
            => new SourceLocation(access.SourceLocation.Uri, new SourceRange(owner.SourceLocation.Range.End.Line, owner.SourceLocation.Range.End.Character,
                access.SourceLocation.Range.End.Line, access.SourceLocation.Range.End.Character)),
        _ => null,
    };

    // a constant whose value names itself - directly, or through the constants it names - has no value to be folded to: "Constant expression required", as
    // MS-VBA reports it however the cycle is made, in a module or in a procedure, and whether or not anything reads the constant (observed in Excel). Each constant on the cycle is one.
    private static VBCompileErrorInfo? CycleError(ISymbolResolver resolver, Symbol constant, ExpressionNode value)
    {
        var start = constant.Uri.AbsoluteUri;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(Uri Scope, ExpressionNode Value)>();
        pending.Push((constant.ParentUri, value));
        while (pending.TryPop(out var next))
        {
            foreach (var (named, _) in NamesOf(resolver, next.Scope, next.Value))
            {
                if (named is not (VBConstantMemberSymbol or VBLocalConstantSymbol))
                {
                    continue;
                }

                if (named.Uri.AbsoluteUri == start)
                {
                    return VBCompileErrorInfo.For(VBCompileErrorId.ConstantExpressionRequired, value.SourceLocation,
                        $"the value of {constant.Name} names {constant.Name} itself");
                }

                if (visited.Add(named.Uri.AbsoluteUri) && ValueOf(named) is { } namedValue)
                {
                    pending.Push((named.ParentUri, namedValue));
                }
            }
        }

        return null;
    }

    private static ExpressionNode? ValueOf(Symbol constant) => constant switch
    {
        VBConstantMemberSymbol { Value: var value } => value,
        VBLocalConstantSymbol { Value: var value } => value,
        _ => null,
    };

    // what the names of a constant expression resolve to, bare, through their modules or through their enumerations, each with where it is named.
    private static IEnumerable<(Symbol Named, ExpressionNode At)> NamesOf(ISymbolResolver resolver, Uri scope, ExpressionNode expression)
    {
        switch (expression)
        {
            case VBUnaryOperatorExpressionNode unary:
                foreach (var named in NamesOf(resolver, scope, unary.Operand))
                {
                    yield return named;
                }

                break;
            case VBBinaryOperatorExpressionNode binary:
                foreach (var named in NamesOf(resolver, scope, binary.Left).Concat(NamesOf(resolver, scope, binary.Right)))
                {
                    yield return named;
                }

                break;
            case IndexExpressionNode call:
                foreach (var named in new[] { call.Callee }.Concat(call.Arguments).SelectMany(part => NamesOf(resolver, scope, part)))
                {
                    yield return named;
                }

                break;
            case SimpleNameExpressionNode name when resolver.ResolveValue(name, ScopeKind.Local, scope).Symbol is { } symbol:
                yield return (symbol, name);
                break;
            case MemberAccessExpressionNode { Owner: { } owner } access when resolver.NamespaceOf(owner, scope) is { } qualifier
                && resolver.ResolveMember(qualifier, access.Member, scope).Symbol is { } member:
                yield return (member, access);
                break;
            case MemberAccessExpressionNode { Owner: SimpleNameExpressionNode owner } access
                when EnumMemberOf(resolver, scope, owner, access.Member.IdentifierName) is { } enumMember:
                yield return (enumMember, access);
                break;
        }
    }

    // `Color.Red`: a member of the Enum the owner names by its name alone.
    private static VBEnumConstMemberSymbol? EnumMemberOf(ISymbolResolver resolver, Uri scope, SimpleNameExpressionNode owner, string name)
        => resolver.ResolveValue(owner, ScopeKind.Local, scope).Symbol is VBEnumMemberSymbol { ResolvedType: VBEnumType enumeration }
            && enumeration.Members.FirstOrDefault(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)) is { } listed
                ? Declared(resolver, listed)
                : null;

    // MS-VBAL §5.2.3.1.3: the bounds an array is declared with are constant expressions (MS-VBA: "Constant expression required", Excel-verified).
    private static IEnumerable<VBCompileErrorInfo> BoundErrors(ISymbolResolver resolver, Symbol array, int optionBase, bool isLocal = false, bool isExplicit = false)
    {
        if (!array.TryGetProperty(SymbolProperties.ArrayBounds, out var bounds) || bounds.IsDefaultOrEmpty)
        {
            yield break;
        }

        foreach (var bound in bounds)
        {
            foreach (var expression in new[] { bound.LowerExpression, bound.UpperExpression }.OfType<ExpressionNode>())
            {
                if (FirstNotConstant(resolver, array.ParentUri, expression, IntrinsicCalls.Len | IntrinsicCalls.LenB, reporting: true) is { } offending)
                {
                    yield return VBCompileErrorInfo.For(VBCompileErrorId.ConstantExpressionRequired, offending.SourceLocation,
                        Describe(offending) ?? string.Empty);
                }
                else if ((isLocal ? LaterLocalError(resolver, array, expression, isExplicit) : MisplacedNameError(resolver, array, expression)) is { } misplaced)
                {
                    yield return misplaced;
                }
            }

            // a bound is a Long (MS-VBAL §5.2.3.1.3: "Let-coerced to Long"): one past its range is an overflow, before any range is looked at (MS-VBA: "Overflow",
            // observed in Excel).
            var outOfRange = new[] { bound.LowerExpression, bound.UpperExpression }.OfType<ExpressionNode>()
                .FirstOrDefault(expression => LiteralValue(expression) is { } value && (value < int.MinValue || value > int.MaxValue));
            if (outOfRange is not null)
            {
                yield return VBCompileErrorInfo.For(VBCompileErrorId.Overflow, outOfRange.SourceLocation,
                    string.Format(Exceptions.VBCompileError_ArrayBoundOverflow_Verbose, array.Name));
                continue;
            }

            // an upper bound less than the lower one leaves the dimension no element (MS-VBA: "Range has no values", Excel-verified). Bounds written as
            // literals are known here; with no lower bound, Option Base says what it is, and an upper bound below zero is less than either.
            if (bound.UpperExpression is { } upper && LiteralValue(upper) is { } upperValue
                && (bound.LowerExpression is { } lower ? LiteralValue(lower) is { } lowerValue && upperValue < lowerValue : upperValue < 0))
            {
                yield return VBCompileErrorInfo.For(VBCompileErrorId.RangeHasNoValues, upper.SourceLocation, array.Name);
            }
        }

        // an array declared with more elements than one of its type holds is out of memory, as a ReDim of one is when it runs (RD-VBAL §5.4.3.3). Bounds
        // written as literals are known here; a dimension with no lower bound starts at the module's Option Base, as the array the runtime makes of it does.
        var literal = bounds.Select(bound => (Lower: bound.LowerExpression is { } lower ? LiteralValue(lower) : optionBase, Upper: bound.UpperExpression is { } upper ? LiteralValue(upper) : null))
            .ToArray();
        var most = VBArrayValue.MaximumLengthOf(array);
        if (literal.All(bound => bound is { Lower: >= int.MinValue and <= int.MaxValue, Upper: >= int.MinValue and <= int.MaxValue })
            && VBArrayValue.LengthOf(literal.Select(bound => ((int)bound.Lower!.Value, (int)bound.Upper!.Value))) > most
            && bounds[^1].UpperExpression is { } last)
        {
            yield return VBCompileErrorInfo.For(VBCompileErrorId.OutOfMemory, last.SourceLocation,
                string.Format(Exceptions.VBCompileError_OutOfMemory_ArrayElements_Verbose, array.Name, most));
        }
    }

    // the value of a numeric literal, or of a negated one.
    private static double? LiteralValue(ExpressionNode expression) => expression switch
    {
        LiteralExpressionNode { StaticValue: VBNumericTypedValue number } => number.AsDouble,
        VBUnaryOperatorExpressionNode { Token: Tokens.NegationOp, Operand: LiteralExpressionNode { StaticValue: VBNumericTypedValue negated } } => -negated.AsDouble,
        _ => null,
    };

    public static VBCompileErrorInfo? ValueError(ISymbolResolver resolver, Uri scope, ExpressionNode value) => ValueError(resolver, scope, value, IntrinsicCalls.None);

    public static VBCompileErrorInfo? ValueErrorOf(ISymbolResolver resolver, Symbol constant, ExpressionNode value)
        => ValueError(resolver, constant.ParentUri, value, constant is VBLocalConstantSymbol ? IntrinsicCalls.Len : IntrinsicCalls.None);

    private static VBCompileErrorInfo? ValueError(ISymbolResolver resolver, Uri scope, ExpressionNode value, IntrinsicCalls admits)
    {
        if (value is LiteralExpressionNode { StaticValue: VBNothingValue })
        {
            return VBCompileErrorInfo.For(VBCompileErrorId.InvalidDataTypeForConstant, value.SourceLocation, "Nothing");
        }

        return FirstNotConstant(resolver, scope, value, admits, reporting: true) is { } offending
            ? VBCompileErrorInfo.For(VBCompileErrorId.ConstantExpressionRequired, offending.SourceLocation, Describe(offending) ?? string.Empty)
            : null;
    }

    // MS-VBAL §5.6.16.1
    public static bool IsConstantExpression(ISymbolResolver resolver, Uri scope, ExpressionNode expression)
        => FirstNotConstant(resolver, scope, expression, IntrinsicCalls.All) is null;

    // whether an expression is a constant expression, where what is known of the expressions of its tree is kept: an expression asked of after those it is
    // made of looks no further than them, so that asking of every call of a nested call takes time that grows with its depth, not with its square.
    internal static bool IsConstantExpression(ISymbolResolver resolver, Uri scope, ExpressionNode expression, Dictionary<ExpressionNode, bool> known)
    {
        if (!known.TryGetValue(expression, out var isConstant))
        {
            known[expression] = isConstant = FirstNotConstant(resolver, scope, expression, IntrinsicCalls.All, known) is null;
        }

        return isConstant;
    }

    // which calls of the standard library's functions MS-VBAL §5.6.16.1 names are constant expressions where they are written. MS-VBA admits Len and LenB
    // in the bounds of an array (observed in Excel: `Dim d(Len(K))`), Len alone in the value of a Const of a procedure
    // (which RDC11021 reports: MS-VBA compiles it, and its run crashes the host), and none in the value of a Const of a module, nor LenB in a procedure's.
    // Where code is run, it evaluates every one of them as it compiles the code.
    [Flags]
    private enum IntrinsicCalls
    {
        None = 0,
        Len = 1 << 0,
        LenB = 1 << 1,
        // Int, Fix, Abs, Sgn, and the conversion functions.
        Others = 1 << 2,
        All = Len | LenB | Others,
    }

    private static readonly ImmutableHashSet<string> OtherIntrinsicFunctions = ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase,
        "Int", "Fix", "Abs", "Sgn", "CBool", "CByte", "CCur", "CDate", "CDbl", "CInt", "CLng", "CLngLng", "CLngPtr", "CSng", "CStr", "CVar");

    // known: whether each expression already asked of is a constant expression, with every call admitted; one that is not is its own first.
    // reporting: what is asked is the part a compile error is reported at. An expression kept as text (VBC00060, RD-VBAL 2.6.1) is not analyzed, so no part
    // of it is reported; it is no constant expression all the same, and is never folded.
    private static ExpressionNode? FirstNotConstant(ISymbolResolver resolver, Uri scope, ExpressionNode expression, IntrinsicCalls admits = IntrinsicCalls.None,
        Dictionary<ExpressionNode, bool>? known = null, bool reporting = false) => expression switch
    {
        _ when known is not null && known.TryGetValue(expression, out var isConstant) => isConstant ? null : expression,
        LiteralExpressionNode => null,
        UnbuiltExpressionTriviaNode => reporting ? null : expression,
        // parentheses, - and Not, of a constant expression.
        VBUnaryOperatorExpressionNode unary => FirstNotConstant(resolver, scope, unary.Operand, admits, known, reporting),
        VBBinaryOperatorExpressionNode binary
            => FirstNotConstant(resolver, scope, binary.Left, admits, known, reporting) ?? FirstNotConstant(resolver, scope, binary.Right, admits, known, reporting),
        IndexExpressionNode { Arguments: [var argument] } call when admits != IntrinsicCalls.None && IsAdmittedFunction(resolver, scope, call.Callee, admits)
            => FirstNotConstant(resolver, scope, argument, admits, known, reporting),
        SimpleNameExpressionNode name => IsConstant(resolver.ResolveValue(name, ScopeKind.Local, scope).Symbol) ? null : name,
        MemberAccessExpressionNode { Owner: { } owner } access => resolver.NamespaceOf(owner, scope) is { } qualifier
            ? IsConstant(resolver.ResolveMember(qualifier, access.Member, scope).Symbol) ? null : access
            : IsMemberOfEnumeration(resolver, scope, owner, access.Member.IdentifierName) ? null : access,
        _ => expression,
    };

    internal static bool IsConstant(Symbol? symbol) => symbol is VBConstantMemberSymbol or VBLocalConstantSymbol or VBEnumConstMemberSymbol;

    // a function of the standard library that MS-VBAL §5.6.16.1 names - those admitted - by its name or through its module (`VBA.Len`): not a procedure
    // of the workspace named the same.
    private static bool IsAdmittedFunction(ISymbolResolver resolver, Uri scope, ExpressionNode callee, IntrinsicCalls admits)
    {
        var symbol = callee switch
        {
            SimpleNameExpressionNode name => resolver.ResolveValue(name, ScopeKind.Local, scope).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when resolver.NamespaceOf(owner, scope) is { } qualifier
                => resolver.ResolveMember(qualifier, access.Member, scope).Symbol,
            _ => null,
        };

        return symbol is VBFunctionMemberSymbol function && RDCore.SDK.Runtime.StdLib.StandardLibrary.IsLibraryMember(function)
            && (admits.HasFlag(IntrinsicCalls.Len) && string.Equals(function.Name, "Len", StringComparison.OrdinalIgnoreCase)
                || admits.HasFlag(IntrinsicCalls.LenB) && string.Equals(function.Name, "LenB", StringComparison.OrdinalIgnoreCase)
                || admits.HasFlag(IntrinsicCalls.Others) && OtherIntrinsicFunctions.Contains(function.Name));
    }

    // `Color.Red`, or `Module1.Color.Red`: a member of the enumeration the owner names.
    private static bool IsMemberOfEnumeration(ISymbolResolver resolver, Uri scope, ExpressionNode owner, string name)
        => EnumerationOf(resolver, scope, owner) is { } enumeration
            && enumeration.Members.Any(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase));

    // the constant a qualified name means: `Module1.K`, `Color.Red` or `Module1.Color.Red`.
    internal static Symbol? QualifiedConstantOf(ISymbolResolver resolver, Uri scope, MemberAccessExpressionNode access) => access.Owner is not { } owner
        ? null
        : resolver.NamespaceOf(owner, scope) is { } qualifier
            ? resolver.ResolveMember(qualifier, access.Member, scope).Symbol
            : EnumerationOf(resolver, scope, owner)?.Members
                .FirstOrDefault(member => string.Equals(member.Name, access.Member.IdentifierName, StringComparison.OrdinalIgnoreCase)) is { } listed
                    ? Declared(resolver, listed) ?? listed
                    : null;

    private static VBEnumType? EnumerationOf(ISymbolResolver resolver, Uri scope, ExpressionNode owner)
    {
        var named = owner switch
        {
            SimpleNameExpressionNode simple => resolver.ResolveValue(simple, ScopeKind.Local, scope).Symbol,
            MemberAccessExpressionNode { Owner: { } namespaceOwner } access when resolver.NamespaceOf(namespaceOwner, scope) is { } qualifier
                => resolver.ResolveMember(qualifier, access.Member, scope).Symbol,
            _ => null,
        };

        return named is VBEnumMemberSymbol { ResolvedType: VBEnumType enumeration } ? enumeration : null;
    }

    private static string? Describe(ExpressionNode expression) => expression switch
    {
        SimpleNameExpressionNode name => name.IdentifierName,
        MemberAccessExpressionNode access => access.Member.IdentifierName,
        IndexExpressionNode { Callee: var callee } => Describe(callee),
        _ => null,
    };
}
