using System.Collections.Frozen;
using RDCore.Runtime.LanguageCore.Binding;
using RDCore.Runtime.LanguageCore.Static.Abstract;
using RDCore.Runtime.LanguageCore.StdLib;
using RDCore.Runtime.LanguageCore.StdLib.Abstract;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Runtime.StdLib;
using RDCore.SDK.Semantics;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §6.1.2.3.1.16, §6.1.2.3.1.18, §6.1.2.10.1.1, §6.1.2.10.1.8, §6.1.2.11.1.14, §6.1.2.11.1.22, §6.1.2.11.1.36
// The functions MS-VBAL declares Variant whose calls MS-VBA types by their arguments: Fix(n) * 7000 of an Integer and Len(s) * 1000000000 of a String
// overflow. The call is a Variant when what it is given is one, and when its name is qualified: VBA.Len(s) returns the Variant that is declared. RD-VBA
// types the call as MS-VBA does, and warns where the difference shows.
public static class ArgumentTypedFunctions
{
    public static bool IsTypedByItsArguments(Symbol procedure) => RuleOf(procedure) is not null;

    // the type of a call, given the declared type of each of its arguments; null when it is the one the procedure declares.
    internal static VBType? DeclaredTypeOfCall(
        StaticEvaluationContext context, VBReturningMemberSymbol procedure, IndexExpressionNode call, Func<ExpressionNode, VBType?> declaredTypeOf)
        => call.Callee is SimpleNameExpressionNode && RuleOf(procedure) is { } rule
            && ArgumentMapping.Map(MemberParameters.Of(procedure), call.Arguments) is { Error: ArgumentMappingError.None, Mapped: { } mapped }
                ? rule(context, [.. mapped.Where(static argument => argument is not (null or MissingArgumentNode))
                    .Select(argument => declaredTypeOf(argument!) is { } type ? ExpressionStaticSemanticsEvaluator.AsOperand(type) : null)])
                : null;

    private delegate VBType? TypeRule(StaticEvaluationContext context, VBType?[] given);

    private static TypeRule? RuleOf(Symbol procedure)
        => procedure.GetProperty(SymbolProperties.ExternalTarget) is { } target && Rules.TryGetValue(target, out var rule)
            && StandardLibrary.IsLibraryMember(procedure) ? rule : null;

    // the rule of each function, by its key, built from its declaration.
    private static readonly FrozenDictionary<string, TypeRule> Rules = new Dictionary<string, TypeRule>
    {
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdMathModule), nameof(IStdMathModule.Abs), 1)] = NumberOf,
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdConversionModule), nameof(IStdConversionModule.Int), 1)] = NumberOf,
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdConversionModule), nameof(IStdConversionModule.Fix), 1)] = NumberOf,
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdMathModule), nameof(IStdMathModule.Sgn), 1)] = static (_, _) => VBIntegerType.TypeInfo,
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), nameof(IStdStringsModule.Len), 1)]
            = static (context, given) => LengthOf(context, given, inMemory: false),
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), nameof(IStdStringsModule.LenB), 1)]
            = static (context, given) => LengthOf(context, given, inMemory: true),
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), nameof(IStdStringsModule.InStr), 4)] = PositionOf,
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), nameof(IStdStringsModule.InStrB), 4)] = PositionOf,
        [StdLibSymbolReader.ExternalTargetOf(typeof(IStdStringsModule), nameof(IStdStringsModule.StrComp), 3)]
            = static (_, given) => given is [var one, var other, ..] && IsSimpleData(one) && IsSimpleData(other) ? VBIntegerType.TypeInfo : null,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // a number is of its own type, and so is a Date. An object is given as the value its default member returns.
    private static VBType? NumberOf(StaticEvaluationContext context, VBType?[] given)
        => given is not [var only] ? null : ValueTypeOf(context, only) switch
        {
            VBNumericType or VBDateType => ValueTypeOf(context, only),
            VBBooleanType => VBIntegerType.TypeInfo,
            VBStringType => VBDoubleType.TypeInfo,
            _ => null,
        };

    private static VBType? ValueTypeOf(StaticEvaluationContext context, VBType? given)
        => given is VBClassType declared
            ? CurrentTypes.Of(context.Resolver, declared).DefaultMember is { ResolvedType: var returned } ? ExpressionStaticSemanticsEvaluator.AsOperand(returned) : null
            : given;

    // the texts alone decide: where the search starts, given first when there are three arguments, and how it compares may each be a Variant.
    private static VBType? PositionOf(StaticEvaluationContext context, VBType?[] given) => given switch
    {
        [_, var searched, var found, ..] when IsSimpleData(searched) && IsSimpleData(found) => VBLongType.TypeInfo,
        [var searched, var found] when IsSimpleData(searched) && IsSimpleData(found) => VBLongType.TypeInfo,
        _ => null,
    };

    // the length of a text is a Long. What is measured as a variable - of any other type, a record, a fixed-length String in bytes - is an Integer, when its
    // size fits one.
    private static VBType? LengthOf(StaticEvaluationContext context, VBType?[] given, bool inMemory) => given switch
    {
        [VBFixedStringType text] when inMemory => SizeType(text.Length * sizeof(char)),
        [VBStringType] => VBLongType.TypeInfo,
        [VBUserDefinedType record] when VBUserDefinedTypeLayout.Of(record, context.Environment is { Is64Bit: false } ? 4 : 8) is var layout
            => SizeType(inMemory ? layout.Size : layout.UnpaddedSize),
        [var variable] when IsSimpleData(variable) => VBIntegerType.TypeInfo,
        _ => null,
    };

    private static VBType SizeType(int size) => size > short.MaxValue ? VBLongType.TypeInfo : VBIntegerType.TypeInfo;

    private static bool IsSimpleData(VBType? type) => type is VBNumericType or VBBooleanType or VBDateType or VBStringType;
}
