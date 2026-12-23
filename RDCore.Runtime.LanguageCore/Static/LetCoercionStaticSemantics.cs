using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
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
            if (sourceType is VBVoidType && OwnPropertyReadError(context, expression) is { } unreadable)
            {
                return StaticSemanticsEvaluationResult.Error(unreadable);
            }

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

        // a record a Variant can't hold, or an array of them, is refused with what MS-VBA says of it (observed in Excel), rather than as a
        // type mismatch.
        if (RecordOf(sourceType) is { } record && destinationType is VBVariantType)
        {
            return StaticSemanticsEvaluationResult.Error(VBCompileErrorInfo.For(VBCompileErrorId.UserDefinedTypeNotCoercibleToVariant,
                expression.SourceLocation,
                string.Format(Exceptions.VBCompileError_UserDefinedTypeNotCoercibleToVariant_Verbose, record)));
        }

        return !IsLetCoercionInvalid(sourceType, destinationType)
            ? StaticSemanticsEvaluationResult.Success(destinationType)
            : StaticSemanticsEvaluationResult.Error(GetStaticCoercionTypeMismatchErrorInfo(expression, operandDeclaredTypes));
    }

    // MS-VBAL §5.3.1.7: a property with no Property Get has no value to read. Its bare name inside its own Property Let is the property, and giving that
    // to a Variant is an invalid use of the property (MS-VBA, recorded in Excel).
    private static VBCompileErrorInfo? OwnPropertyReadError(StaticEvaluationContext context, ExpressionNode expression)
        => expression is SimpleNameExpressionNode name
            && StatementStaticSemanticsEvaluator.AccessorsOf(context, name) is { } accessors
            && !accessors.OfType<VBPropertyGetMemberSymbol>().Any()
            && accessors.OfType<VBPropertyLetMemberSymbol>().Any(let => let.Uri.AbsoluteUri == context.Scope.Uri.AbsoluteUri)
                ? VBCompileErrorInfo.For(VBCompileErrorId.InvalidUseOfProperty, name.SourceLocation, name.IdentifierName)
                : null;

    public static string? RecordOf(VBType type) => type switch
    {
        VBUserDefinedType { Symbol.Name: var name } and not VBExternalUserDefinedType => name,
        VBArrayType { ItemType: VBUserDefinedType { Symbol.Name: var name } and not VBExternalUserDefinedType } => name,
        _ => null,
    };

    // the double negatives follow the specification's own wording, deliberately.
    private static bool IsLetCoercionInvalid(VBType source, VBType destination, System.Collections.Immutable.ImmutableHashSet<string>? followed = null) => source switch
    {
        VBType when destination is VBFixedSizeArrayType => true,
        INumericType or VBBooleanType or VBDateType when destination is VBResizableByteArrayType => true,
        VBType when AnyTypeExceptNonByteResizableArrayOr(source, typeof(VBFixedSizeArrayType), typeof(VBVariantType)) && IsNonByteResizableArray(destination) => true,
        VBType and not VBUserDefinedType and not VBVariantType when destination is VBUserDefinedType => true,
        VBType and not VBVariantType when destination is VBObjectType or VBClassType => true,
        // a class to a value type is its default member's value, which ObjectValueStaticSemantics checks first, saying what MS-VBA does where it differs.
        VBClassType type when type.DefaultMember is null || IsDefaultMemberInvalid(type, destination, followed) => true,
        VBFixedSizeArrayType or VBResizableArrayType and not VBResizableByteArrayType
            when destination is not VBVariantType && (destination is not VBArrayType
                || destination is VBResizableArrayType dstArray && source is VBArrayType srcArray && !IsSameItemType(dstArray.ItemType, srcArray.ItemType)) => true,
        VBUserDefinedType srcUdt when destination is not VBVariantType
            && (destination is not VBUserDefinedType || destination is VBUserDefinedType dstUdt && !srcUdt.Equals(dstUdt)) => true,
        VBUserDefinedType and not VBExternalUserDefinedType when destination is VBVariantType => true,
        VBArrayType srcArray when srcArray.ItemType is VBUserDefinedType and not VBExternalUserDefinedType && destination is VBVariantType => true,
        VBArrayType srcArray when srcArray.ItemType is VBFixedStringType && destination is VBVariantType => true,

        // MS-VBAL §5.5.1.1 (below its table) refuses to let-coerce a LongLong implicitly to anything but a LongLong or a Variant. MS-VBA refuses only what
        // is narrower than it - Byte, Integer, Long (an Enum is one, §5.2.3.4), Currency - and lets Double, Single, String, Boolean and Date have it
        // (observed in Excel); RD-VBA does what MS-VBA does. A 64-bit LongPtr is a LongLong (§2.2), and a 32-bit one a Long.
        VBLongLongType or VBLongPtrType_x64
            when destination is VBByteType or VBIntegerType or VBLongType or VBEnumType or VBCurrencyType or VBLongPtrType_x86 => true,

        // MS-VBAL 5.5.1.1's "source declared type OR LITERAL": the Nothing literal is told by its expression, not by a type, so DetermineDeclaredType asks
        // ObjectValueStaticSemantics, which reports it as MS-VBA does (Invalid use of object) before these rules are consulted.

        _ => false
    };

    // whether the value a class's default member gives is one the destination cannot take. A class of a library holds itself - its default member's type is the
    // class - so one that leads back to a class already followed gives what that class gives, which this is already asking: it is not what refuses. The classes of
    // the workspace are followed as they always were: a type of one holds the copy of it made before its default member was known, which has none.
    private static bool IsDefaultMemberInvalid(VBClassType type, VBType destination, System.Collections.Immutable.ImmutableHashSet<string>? followed)
    {
        if (SymbolProperties.IsOfALibraryProject(type.Symbol))
        {
            var address = type.Symbol.Uri.AbsoluteUri;
            if (followed?.Contains(address) == true)
            {
                return false;
            }

            followed = (followed ?? []).Add(address);
        }

        return IsLetCoercionInvalid(type.DefaultMember!.ResolvedType, destination, followed);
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
