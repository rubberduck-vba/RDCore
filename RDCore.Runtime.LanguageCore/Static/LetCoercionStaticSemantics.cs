using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.5.1.1
public record class LetCoercionStaticSemantics : StaticSemantics
{
    private static readonly Lazy<LetCoercionStaticSemantics> _instance = new(() => new(), LazyThreadSafetyMode.PublicationOnly);
    public static IStaticSemantics Instance => _instance.Value;

    public override StaticSemanticsEvaluationResult DetermineDeclaredType(StaticEvaluationContext context, ExpressionNode expression, params VBType[] operandDeclaredTypes)
    {
        var destinationType = operandDeclaredTypes[(int)InputIndex.CoercionDestinationType];
        var sourceType = operandDeclaredTypes[(int)InputIndex.CoercionSourceValue];

        // what an object's class declares is read from the class as the composition has it now, not as it was when the declaration was bound.
        if (sourceType is VBClassType declaredClass)
        {
            sourceType = CurrentTypes.Of(context.Resolver, declaredClass);
        }

        // MS-VBAL §3.3.5.2: the Empty and Null literals have a declared type of Variant, which is valid to Let-coerce to an array; the value each holds is
        // not, and raises 13 when it runs (MS-VBA, recorded in Excel).
        if (sourceType is VBEmptyType or VBNullType && destinationType is VBArrayType)
        {
            sourceType = VBVariantType.TypeInfo;
        }

        if (destinationType is VBVariantType)
        {
            ObjectValueStaticSemantics.MarkLetCoerced(context.Facts, expression);
        }

        // an object of a class that has no default member has no value to give a Variant either: MS-VBA compiles it, and raises 438 when it runs (RD-VBAL 5.5.1.1).
        if (sourceType is VBClassType { DefaultMember: null } && destinationType is VBVariantType)
        {
            return StaticSemanticsEvaluationResult.Success(destinationType);
        }

        // a destination of a value type expects a value of the source: an object stands for its default member's value, which it must have.
        if (ObjectValueStaticSemantics.IsValueType(destinationType))
        {
            var value = ObjectValueStaticSemantics.ValueOf(context, expression, sourceType, ValueDestination.TypedValue);
            if (value.IsError)
            {
                return value;
            }

            sourceType = value.Result!;
        }

        if (NeverConverts(context, expression, destinationType) is { } never)
        {
            return StaticSemanticsEvaluationResult.Error(never);
        }

        // a record a Variant can't hold, or an array of them, is refused with what MS-VBA says of it (observed in Excel), rather than as a
        // type mismatch.
        if (RecordOf(sourceType) is { } record && destinationType is VBVariantType)
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.UserDefinedTypeNotCoercibleToVariant,
                expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_UserDefinedTypeNotCoercibleToVariant_Verbose, record)));
        }

        return !IsLetCoercionInvalid(context.Resolver, sourceType, destinationType)
            ? StaticSemanticsEvaluationResult.Success(destinationType)
            : StaticSemanticsEvaluationResult.Error(GetStaticCoercionTypeMismatchErrorInfo(expression, operandDeclaredTypes));
    }

    // RD-VBAL §5.5.1.1: a value written out that no run could give the destination is refused as the code compiles, where MS-VBA raises 13 or 94 when it
    // runs: the literal Null, the library's CVErr (MS-VBAL §5.5.1.2.9), and a String literal that is no number and no date in any regional setting. Only
    // as written there: in parentheses, concatenated, or named by a constant or a variable, the value is what the run makes of it.
    internal static VBCompileErrorInfo? NeverConverts(StaticEvaluationContext context, ExpressionNode expression, VBType destination)
    {
        var numberOrDate = destination is INumericType or VBEnumType or VBDateType;
        if (!numberOrDate && destination is not (VBBooleanType or VBStringType))
        {
            return null;
        }

        return expression switch
        {
            LiteralExpressionNode { StaticValue: VBNullValue } => VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfNull, expression.SourceLocation,
                $"Null is never a {destination.Name}: only a Variant holds it."),
            // every number has a digit but a hexadecimal or octal one, which has a '&', and so has every date and time. True and False have words of their
            // own in each language of Windows, so a String is never said not to be a Boolean.
            LiteralExpressionNode { StaticValue: VBStringValue text } when numberOrDate && !text.Value.Any(c => char.IsDigit(c) || c == '&')
                => Mismatch(expression, VBStringType.TypeInfo.Name, destination),
            IndexExpressionNode call when IsCVErr(context, call.Callee) => Mismatch(expression, "Error", destination),
            _ => null,
        };
    }

    private static VBCompileErrorInfo Mismatch(ExpressionNode expression, string source, VBType destination)
        => VBCompileErrorInfo.For(VBCompileErrorId.TypeMismatch, expression.SourceLocation,
            $"{Exceptions.VBCompileError_LetCoercionTypeMismatch_Verbose} ({source} → {destination.Name})");

    // the standard library's CVErr, by its name or through its module (`VBA.CVErr`): not a procedure of the workspace named the same.
    private static bool IsCVErr(StaticEvaluationContext context, ExpressionNode callee)
    {
        var symbol = callee switch
        {
            SimpleNameExpressionNode name => context.Resolver.ResolveValue(name, ScopeKind.Local, context.Scope.Uri).Symbol,
            MemberAccessExpressionNode { Owner: { } owner } access when context.NamespaceOf(owner) is { } qualifier
                => context.Resolver.ResolveMember(qualifier, access.Member, context.Scope.Uri).Symbol,
            _ => null,
        };

        return symbol is VBFunctionMemberSymbol { Name: var functionName } function
            && RDCore.SDK.Runtime.StdLib.StandardLibrary.IsLibraryMember(function)
            && string.Equals(functionName, "CVErr", StringComparison.OrdinalIgnoreCase);
    }

    public static string? RecordOf(VBType type) => type switch
    {
        VBUserDefinedType { Symbol.Name: var name } and not VBExternalUserDefinedType => name,
        VBArrayType { ItemType: VBUserDefinedType { Symbol.Name: var name } and not VBExternalUserDefinedType } => name,
        _ => null,
    };

    // the double negatives follow the specification's own wording, deliberately.
    private static bool IsLetCoercionInvalid(ISymbolResolver resolver, VBType source, VBType destination, System.Collections.Immutable.ImmutableHashSet<string>? followed = null) => source switch
    {
        VBType when destination is VBFixedSizeArrayType => true,
        INumericType or VBBooleanType or VBDateType when destination is VBResizableByteArrayType => true,
        VBType when AnyTypeExceptNonByteResizableArrayOr(source, typeof(VBFixedSizeArrayType), typeof(VBVariantType)) && IsNonByteResizableArray(destination) => true,
        VBType and not VBUserDefinedType and not VBVariantType when destination is VBUserDefinedType => true,
        VBType and not VBVariantType when destination is VBObjectType or VBClassType => true,
        // a class to a value type is its default member's value, which ObjectValueStaticSemantics checks first, saying what MS-VBA does where it differs.
        VBClassType declared when CurrentTypes.Of(resolver, declared) is var type
            && (type.DefaultMember is null || IsDefaultMemberInvalid(resolver, type, destination, followed)) => true,
        VBFixedSizeArrayType or VBResizableArrayType and not VBResizableByteArrayType
            when destination is not VBVariantType && (destination is not VBArrayType
                || destination is VBResizableArrayType dstArray && source is VBArrayType srcArray
                    && !IsSameItemType(VBEnumType.AsDeclaredType(dstArray.ItemType), VBEnumType.AsDeclaredType(srcArray.ItemType))) => true,
        VBUserDefinedType srcUdt when destination is not VBVariantType
            && (destination is not VBUserDefinedType || destination is VBUserDefinedType dstUdt && !srcUdt.Equals(dstUdt)) => true,
        VBUserDefinedType and not VBExternalUserDefinedType when destination is VBVariantType => true,
        VBArrayType srcArray when srcArray.ItemType is VBUserDefinedType and not VBExternalUserDefinedType && destination is VBVariantType => true,
        VBArrayType srcArray when srcArray.ItemType is VBFixedStringType && destination is VBVariantType => true,

        // MS-VBAL §5.5.1.1 (below its table) refuses to let-coerce a LongLong implicitly to anything but a LongLong or a Variant. MS-VBA refuses only what
        // is narrower than it - Byte, Integer, Long (an Enum is one, §5.2.3.4), Currency - and lets Double, Single, String, Boolean and Date have it
        // (observed in Excel); RD-VBA does what MS-VBA does. A 64-bit LongPtr is a LongLong (§2.2), and a 32-bit one a Long.
        VBLongLongType when destination is VBByteType or VBIntegerType or VBLongType or VBEnumType or VBCurrencyType => true,

        // MS-VBAL 5.5.1.1's "source declared type OR LITERAL": the Nothing literal is told by its expression, not by a type, so DetermineDeclaredType asks
        // ObjectValueStaticSemantics, which reports it as MS-VBA does (Invalid use of object) before these rules are consulted.

        _ => false
    };

    // whether the value a class's default member gives is one the destination cannot take. A class of a library holds itself - its default member's type is the
    // class - so one that leads back to a class already followed gives what that class gives, which this is already asking: it is not what refuses. A class of
    // the workspace that leads back to itself gives no value.
    private static bool IsDefaultMemberInvalid(ISymbolResolver resolver, VBClassType type, VBType destination, System.Collections.Immutable.ImmutableHashSet<string>? followed)
    {
        var address = type.Symbol.Uri.AbsoluteUri;
        if (followed?.Contains(address) == true)
        {
            return !SymbolProperties.IsOfALibraryProject(type.Symbol);
        }

        followed = (followed ?? []).Add(address);

        return IsLetCoercionInvalid(resolver, type.DefaultMember!.ResolvedType, destination, followed);
    }

    // the element types of two arrays are the same type when they are: a class is the same class when it is the same class module, whichever of
    // the records that describe it each array was declared with - one built when the module's symbols were read, another when a declaration's
    // type was resolved - and which differ in what they carry (its members) while naming the one class.
    private static bool IsSameItemType(VBType left, VBType right)
        => left is VBClassType leftClass && right is VBClassType rightClass
            ? string.Equals(leftClass.Symbol.Uri.AbsoluteUri, rightClass.Symbol.Uri.AbsoluteUri, StringComparison.Ordinal)
            : left == right;

    // matched by kind, not by value: a parameterized type has one instance per element type.
    private static bool AnyTypeExceptNonByteResizableArrayOr(VBType source, params Type[] exceptTypeKinds)
        => !IsNonByteResizableArray(source) && !exceptTypeKinds.Any(kind => kind.IsInstanceOfType(source));
    private static bool IsNonByteResizableArray(VBType type) => type is VBResizableArrayType and not VBResizableByteArrayType;
}
