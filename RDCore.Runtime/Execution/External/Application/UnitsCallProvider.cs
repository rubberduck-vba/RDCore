using RDCore.Runtime.LanguageCore.Errors;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Workspace.Forms;
using static RDCore.Runtime.Execution.External.Application.GlobalObjects;

namespace RDCore.Runtime.Execution.External.Application;

// RDForms' module Units (RD-VBAL 6.7), which the platform computes itself: no form host is asked, and no RDForms process.
internal sealed class UnitsCallProvider : IExternalCallProvider
{
    private static readonly Dictionary<string, Func<double, double>> Conversions = new(StringComparer.Ordinal)
    {
        ["RDForms.Units.TwipsToPixels/method"] = LengthUnits.TwipsToPixels,
        ["RDForms.Units.PixelsToTwips/method"] = LengthUnits.PixelsToTwips,
        ["RDForms.Units.PointsToPixels/method"] = LengthUnits.PointsToPixels,
        ["RDForms.Units.PixelsToPoints/method"] = LengthUnits.PixelsToPoints,
        ["RDForms.Units.InchesToPixels/method"] = LengthUnits.InchesToPixels,
        ["RDForms.Units.PixelsToInches/method"] = LengthUnits.PixelsToInches,
    };

    public bool CanDispatch(ExternalCallRequest request)
        => !request.IsCreation
            && request.Member.GetProperty(SymbolProperties.ExternalTarget) is { } key
            && Conversions.ContainsKey(key);

    public RuntimeSemanticsEvaluationResult Dispatch(ExternalCallRequest request, IRuntimeSymbolResolver resolver)
    {
        var conversion = Conversions[request.Member.GetProperty(SymbolProperties.ExternalTarget)!];
        if (request.Arguments is not [var argument] || Read(argument, VBDoubleType.TypeInfo, resolver) is not VBDoubleValue { Value: var length })
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        var converted = conversion(length);
        return double.IsInfinity(converted)
            ? Error(VBRuntimeErrorId.Overflow, request, "the result is past what a Double holds")
            : Success(new VBDoubleValue(converted));
    }
}
