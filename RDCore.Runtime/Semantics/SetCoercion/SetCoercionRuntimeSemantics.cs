using RDCore.SDK;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Semantics.SetCoercion;

/// <summary>
/// <strong>MS-VBAL 5.5.2.2</strong> Set-coercion (run-time semantics).
/// </summary>
/// <remarks>
/// A <see cref="VBObjectValue"/>'s own <c>TypeInfo</c> is always the generic <see cref="VBObjectType"/>
/// (confirmed: <c>NewExpressionRuntimeSemantics</c> is the only production site constructing one, and
/// it never sets anything but that) — a live object's <em>actual</em> class is only known by looking up
/// its <see cref="IObjectInstance.ClassModule"/> through <see cref="IRuntimeSession.TryGetInstance"/>.
/// The same-or-implements-class compatibility check (MS-VBAL 5.5.2.2.1) walks
/// <see cref="VBClassType.Supertypes"/> from there — today that is only ever the default
/// <c>[VBObjectType.TypeInfo]</c> (nothing in the codebase yet populates it from a class's real
/// <c>Implements</c> clauses), so this check currently only ever succeeds for an exact same-class
/// match; it becomes meaningful the moment something populates <c>Supertypes</c>, with no changes
/// needed here.
/// </remarks>
public sealed record class SetCoercionRuntimeSemantics(IErrorDetailsRecorder ErrorDetails) : ISetCoercionRuntimeSemantics
{
    public RuntimeSemanticsEvaluationResult EvaluateSetCoercion(IRuntimeSession session, ExpressionNode expression, VBTypedValue source, VBType destinationType)
    {
        // a value that is not known (an analysis assumed it) coerces to a value that is not known either: the Nothing it holds is its type's
        // default, not a value the code gave it.
        var isKnown = !source.IsIndeterminate;

        // a Variant source's own TypeInfo mirrors its wrapped value's, but the object pattern-match
        // below needs the real wrapped value, not the box around it - unwrap here, once (recursively -
        // a Variant may wrap another Variant), before anything else runs. Same fix as LetCoercion's own
        // (LetCoercionRuntimeSemanticsProvider.EvaluateLetCoercionSemantics).
        while (source is VBVariantValue { TypedValue: var wrapped })
        {
            source = wrapped;
            isKnown &= !source.IsIndeterminate;
        }

        var coerced = Coerce(session, expression, source, destinationType);
        return isKnown || !coerced.IsSuccess ? coerced : RuntimeSemanticsEvaluationResult.Success(coerced.Result!.AsIndeterminate());
    }

    private RuntimeSemanticsEvaluationResult Coerce(IRuntimeSession session, ExpressionNode expression, VBTypedValue source, VBType destinationType)
    {
        if (source is not VBObjectValue sourceObject)
        {
            // MS-VBAL 5.5.2.2.2: source isn't an object reference at all.
            return RuntimeSemanticsEvaluationResult.Error(destinationType is VBVariantType
                ? OnSetCoercionTypeMismatch(expression)
                : OnSetCoercionObjectRequired(expression));
        }

        if (sourceObject.IsNothing())
        {
            // MS-VBAL 5.5.2.2.1: Nothing -> any class/Object/Variant destination always succeeds.
            return RuntimeSemanticsEvaluationResult.Success(destinationType is VBVariantType ? new VBVariantValue(VBObjectValue.Nothing) : VBObjectValue.Nothing);
        }

        if (destinationType is VBObjectType or VBVariantType)
        {
            // late-bound / catch-all destination: any real object reference is compatible. A Variant holds the reference itself, as it is now: the
            // source is a view of the variable it was read from, and would be whatever that variable holds next (`Set v = o: Set o = Nothing`).
            return RuntimeSemanticsEvaluationResult.Success(destinationType is VBVariantType ? new VBVariantValue(DataValues.Copy(sourceObject)) : sourceObject);
        }

        if (destinationType is VBClassType destinationClass)
        {
            // an object of a server is what it answers to (QueryInterface): a form's control is a MSForms.Control, the extender it is wrapped in.
            if (Execution.External.Automation.ServerObjects.IsInstanceOf(session, sourceObject.Value, destinationClass.Symbol) is { } answered)
            {
                return answered ? RuntimeSemanticsEvaluationResult.Success(sourceObject) : RuntimeSemanticsEvaluationResult.Error(OnSetCoercionTypeMismatch(expression));
            }

            return session.Symbols.TryGetInstance(sourceObject.Value, out var instance)
                && IsCompatibleClass(VBClassType.FromClassModule(
                    Execution.External.Automation.ServerObjects.ClassOf(session, sourceObject.Value, instance.ClassModule)), destinationClass)
                    ? RuntimeSemanticsEvaluationResult.Success(sourceObject)
                    : RuntimeSemanticsEvaluationResult.Error(OnSetCoercionTypeMismatch(expression));
        }

        return RuntimeSemanticsEvaluationResult.Error(OnSetCoercionTypeMismatch(expression));
    }

    // a library project's IUnknown is the root interface: an object of any class is one, as it is an Object. A class named IUnknown in a referenced source
    // project is a class like any other.
    private static bool IsRootInterface(VBClassType type)
        => type.Symbol.Name.Equals("IUnknown", StringComparison.OrdinalIgnoreCase)
            && SymbolProperties.IsOfALibraryProject(type.Symbol) && !string.IsNullOrEmpty(type.Symbol.GetProperty(SymbolProperties.Library));

    private static bool IsCompatibleClass(VBClassType source, VBClassType destination, HashSet<Uri>? visited = null)
    {
        if (string.Equals(source.Symbol.Uri.AbsoluteUri, destination.Symbol.Uri.AbsoluteUri, StringComparison.Ordinal) || IsRootInterface(destination))
        {
            return true;
        }

        visited ??= [];
        if (!visited.Add(source.Symbol.Uri))
        {
            return false; // already visited - guards against a cyclical Implements graph.
        }

        return source.Supertypes.Any(supertype => supertype is VBClassType superClass && IsCompatibleClass(superClass, destination, visited));
    }

    private VBRuntimeErrorInfo OnSetCoercionTypeMismatch(ExpressionNode expression) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, expression.SourceLocation,
            ErrorDetails.Record(Exceptions.SetCoercionRuntimeErrorExceptionTypeMismatch_Verbose, expression, []));

    private VBRuntimeErrorInfo OnSetCoercionObjectRequired(ExpressionNode expression) =>
        VBRuntimeErrorInfo.For(VBRuntimeErrorId.ObjectRequired, expression.SourceLocation,
            ErrorDetails.Record(Exceptions.SetCoercionRuntimeErrorExceptionObjectRequired_Verbose, expression, []));
}
