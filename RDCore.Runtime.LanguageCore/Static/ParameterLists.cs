using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Semantics;
using System.Collections.Immutable;

namespace RDCore.Runtime.LanguageCore.Static;

// MS-VBAL §5.3.1.8, §5.3.1.9
internal static class ParameterLists
{
    public static string? Incompatibility(
        ImmutableArray<VBParameterSymbol> candidate, ImmutableArray<VBParameterSymbol> required, bool optionalsAndDefaults = false)
    {
        candidate = MemberParameters.WithoutMe(candidate);
        required = MemberParameters.WithoutMe(required);

        if (candidate.Length != required.Length)
        {
            return $"it has {candidate.Length} parameter(s) and {required.Length} are required";
        }

        for (var i = 0; i < required.Length; i++)
        {
            if (!SameType(candidate[i].ResolvedType, required[i].ResolvedType))
            {
                return $"parameter {i + 1} is a {candidate[i].ResolvedType.Name} and a {required[i].ResolvedType.Name} is required";
            }

            if (IsByRef(candidate[i].ParameterKind) != IsByRef(required[i].ParameterKind))
            {
                return $"parameter {i + 1} is passed {Mechanism(candidate[i])} and {Mechanism(required[i])} is required";
            }

            if (optionalsAndDefaults && DifferenceInOptionality(candidate[i], required[i]) is { } difference)
            {
                return $"parameter {i + 1} {difference}";
            }
        }

        return null;
    }

    // an Enum is the declared type Long (§5.2.3.4), and a LongPtr is equal to the type it is an alias of (§2.2). Two snapshots of a class have one name.
    public static bool SameType(VBType left, VBType right)
        => left is VBUnknownType || right is VBUnknownType
            || VBEnumType.AsDeclaredType(left).Equals(VBEnumType.AsDeclaredType(right))
            || string.Equals(VBEnumType.AsDeclaredType(left).Name, VBEnumType.AsDeclaredType(right).Name, StringComparison.OrdinalIgnoreCase);

    private static bool IsByRef(ParameterKind kind) => kind is ParameterKind.ImplicitByRef or ParameterKind.ExplicitByRef;

    private static string Mechanism(VBParameterSymbol parameter) => IsByRef(parameter.ParameterKind) ? "ByRef" : "ByVal";

    private static string? DifferenceInOptionality(VBParameterSymbol candidate, VBParameterSymbol required)
    {
        if (candidate is ParamArrayParameterSymbol != required is ParamArrayParameterSymbol)
        {
            return required is ParamArrayParameterSymbol ? "is not a ParamArray" : "is a ParamArray and is not required to be";
        }

        if (candidate.IsOptional != required.IsOptional)
        {
            return required.IsOptional ? "is not Optional" : "is Optional and is not required to be";
        }

        // 🚧 TODO only a default that is a literal is compared: a constant expression is not reduced here.
        return candidate.DefaultValue is LiteralExpressionNode left && required.DefaultValue is LiteralExpressionNode right
            && !Equals(left.StaticValue, right.StaticValue)
                ? "has a different default value"
                : null;
    }
}
