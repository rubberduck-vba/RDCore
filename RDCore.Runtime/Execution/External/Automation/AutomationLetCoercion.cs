using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;

namespace RDCore.Runtime.Execution.External.Automation;

/// <summary>
/// The let-coercion of a program for the objects that are not written in RD-VBA: the conversions its own assignments make, by its regional settings.
/// </summary>
/// <param name="regional">The regional settings of the program.</param>
internal sealed class AutomationLetCoercion(RegionalSettings regional) : ILetCoercion
{
    /// <inheritdoc/>
    public int LetCoerce(object? value, VBType type, out object? result)
    {
        if (type is not (VBNumericType or VBBooleanType or VBDateType or VBStringType))
        {
            throw new ArgumentException($"A value is not let-coerced to '{type.Name}': it is no numeric type, Boolean, Date or String.", nameof(type));
        }

        result = null;

        var source = AutomationMarshaller.ValueOf(value, regional, (_, _) => VBObjectValue.Nothing);
        if (source is VBObjectValue)
        {
            return (int)VBRuntimeErrorId.TypeMismatch;
        }

        var coerced = ValueConversions.VariantToDeclared(source, type, regional);
        if (!coerced.IsSuccess)
        {
            return (int)(coerced.Error ?? VBRuntimeErrorId.TypeMismatch);
        }

        result = AutomationMarshaller.ToAutomation(coerced.Value!, _ => null);
        return 0;
    }
}
