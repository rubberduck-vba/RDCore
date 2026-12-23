using RDCore.Runtime.Execution;
using RDCore.Runtime.Execution.Memory;
using RDCore.Runtime.Semantics.Abstract;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK;
using RDCore.SDK.Runtime.Abstract;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Model.Values.Bindings;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics.Builders;
using RDCore.SDK.Semantics.Context;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flags;
using RDCore.Runtime.LanguageCore.Errors;
using RDCore.Runtime.Semantics.SetCoercion;

namespace RDCore.Runtime.Semantics.Statements;

/// <summary>
/// <strong>MS-VBAL §5.4.3.6-7</strong> the <c>LSet</c> and <c>RSet</c> statements — assignment into a target
/// of a <em>fixed width</em>, which is what makes them two statements rather than one more
/// <see cref="AssignmentKind"/> of an ordinary assignment.
/// </summary>
/// <remarks>
/// Neither statement lets the target change size. Both read the width off the target's <em>current</em> value
/// and fit the source into exactly that many characters — padding with spaces when it is short, truncating
/// when it is long — differing only in which end the padding goes: <c>LSet</c> left-aligns, <c>RSet</c> right-
/// aligns. That the width comes from the value rather than from the declared type is what makes them useful on
/// a fixed-length <c>String</c>, and harmless on a variable-length one.
/// <para>
/// <c>LSet</c> has a second, unrelated job: between two UDT variables it is a <em>byte</em> copy
/// (<see cref="VBUserDefinedTypeImage"/>), which is how VBA fakes a union. <c>RSet</c> has no such form —
/// §5.4.3.7 admits only <c>String</c> and <c>Variant</c>.
/// </para>
/// <para>
/// <see cref="Analyze"/> establishes the facts about the statement as <see cref="FixedAssignmentSemanticFlags"/>, which
/// <see cref="Evaluate"/> reads back to know which form it is, and which an analyzer reads to say what is worth saying about it: that
/// the byte copy of a record that has a variable-length <c>String</c> member is not what it is in MS-VBA, for one.
/// </para>
/// </remarks>
/// <param name="Expressions">Evaluates the source expression.</param>
/// <param name="LetCoercion">Let-coerces it to <c>String</c>, which both statements require of it.</param>
/// <param name="Assignments">Let-assigns the fitted string into the target.</param>
/// <param name="SetCoercion">Says whether an object a record's <c>LSet</c> gives a class-typed field is one <c>Set</c> would give it.</param>
public sealed record class FixedAssignmentRuntimeSemantics(
    RuntimeExpressionEvaluator Expressions,
    ILetCoercionRuntimeSemanticsProvider LetCoercion,
    LetAssignmentEvaluator Assignments,
    ISetCoercionRuntimeSemantics SetCoercion)
    : StatementRuntimeSemantics<FixedAssignmentSemanticContext, FixedAssignmentSemanticFlags>
{
    /// <summary>The character a short value is padded with — U+0020, as the specification spells it.</summary>
    private const char Padding = ' ';

    /// <summary>
    /// The observation of the analysis the statement is evaluated for, if it is: told what the statement is (<see cref="FixedAssignmentStatementFact"/>).
    /// </summary>
    public AnalysisObservation? Observation { get; init; }

    /// <summary>
    /// Executes an <c>LSet</c> or <c>RSet</c> statement.
    /// </summary>
    /// <param name="session">The session the statement runs in.</param>
    /// <param name="context">The evaluation context of the statement.</param>
    /// <param name="assignment">The statement, whose <see cref="AssignmentStatementNode.Kind"/> says which
    /// end the padding goes.</param>
    public RuntimeExecutionOutcome Execute(
        IRuntimeSession session, RuntimeEvaluationContext context, AssignmentStatementNode assignment)
    {
        // a variable is bound once, and read through the slot it is bound to.
        var bound = Expressions.BoundVariableOf(session, assignment.Target, context);
        var symbol = bound?.Variable;
        VBTypedValue current;
        List<RuntimeExpressionEvaluator.EvaluatedSubscripts>? place = null;
        if (symbol is not null || Assignments.TryResolveTarget(session, context, assignment.Target, out symbol))
        {
            var handle = bound is not null ? Expressions.BindingOf(session, bound).Handle : session.Symbols.Resolver.GetValue(symbol!);
            current = ((SDK.Model.Symbols.Abstract.ITypedSymbol)symbol!).ResolvedType.CreateValue(handle.ForReading());
        }
        else
        {
            // a field of a record, an element of an array, a field of an element: what the target holds is what its expression reads, and a record it reads
            // is the record itself, which a byte copy fills in place. It is one place, read here and assigned below: its subscripts are evaluated once.
            if (Assignments.EvaluatePlace(session, context, assignment.Target, out place) is { } unresolved)
            {
                return unresolved;
            }

            var read = Assignments.EvaluateResolved(session, context, assignment.Target, place);
            if (!read.IsSuccess)
            {
                return read.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(read.ErrorInfo!);
            }

            current = read.Result!;
        }

        var evaluated = Expressions.Evaluate(session, assignment.Value, context);
        if (!evaluated.IsSuccess)
        {
            return evaluated.IsInternalError
                ? RuntimeExecutionOutcome.InternalError
                : RuntimeExecutionOutcome.Error(evaluated.ErrorInfo!);
        }

        var source = evaluated.Result!;

        // a Variant that holds a value of another type is fitted as the String it reads as, and holds that String after: `v = 12345: RSet v = "x"` gives
        // "    x" (MS-VBA, Excel-verified), where MS-VBAL §5.4.3.6 would have the value type be String or a record.
        if (current is VBVariantValue && Unwrapped(current) is { IsIndeterminate: false } held and not (VBStringValue or VBUserDefinedTypeValue or VBObjectValue or VBArrayValue))
        {
            var text = LetCoercion.EvaluateLetCoercionSemantics(session.Symbols.Resolver, assignment.Target, new()
            {
                NodeId = assignment.Identity,
                SourceValue = held,
                DestinationTypeDesc = new(VBStringType.TypeInfo),
                Site = ConversionSite.StringStatement,
            });
            if (!text.IsSuccess)
            {
                return text.IsApplicable ? RuntimeExecutionOutcome.Error(text.ErrorInfo!) : RuntimeExecutionOutcome.InternalError;
            }

            current = text.Result!;
        }

        var builder = new SemanticContextFlagsBuilder<FixedAssignmentSemanticContext, FixedAssignmentSemanticFlags>();
        Analyze(session, new ConversionOperationSemanticContext(), builder, assignment, current, source);
        var semantics = builder.Build();

        // what the statement is depends on the types of the target and the source, and not on their values: it is a fact whatever they hold.
        Observation?.OnStatement(new FixedAssignmentStatementFact(
            assignment.Identity, assignment.SourceLocation, assignment.Kind is AssignmentKind.LSet ? Tokens.LSet : Tokens.RSet, semantics.Flags));

        var result = Evaluate(session, semantics, assignment, current, source);
        if (!result.IsSuccess)
        {
            return result.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(result.ErrorInfo!);
        }

        // the byte copy of one record over another is done in place: a UDT has location identity, and LSet assigns no new one.
        return semantics.Flags.HasFlag(FixedAssignmentSemanticFlags.UserDefinedTypeCopy)
            ? RuntimeExecutionOutcome.Next
            : symbol is not null
                ? Assignments.Assign(session, context, assignment, symbol, assignment.Target, assignment.Value, result.Result!)
                : Assignments.AssignResolved(session, context, assignment, assignment.Target, place, assignment.Value, result.Result!);
    }

    public override ISemanticFlagsAccumulator<FixedAssignmentSemanticFlags> Analyze(
        IRuntimeSession session,
        ConversionOperationSemanticContext conversionContext,
        ISemanticFlagsAccumulator<FixedAssignmentSemanticFlags> builder,
        SyntaxNode node,
        params VBTypedValue[] inputs)
    {
        if (node is not AssignmentStatementNode assignment || inputs is not [var current, var source])
        {
            return builder;
        }

        switch ((Unwrapped(current), Unwrapped(source)))
        {
            case (VBUserDefinedTypeValue target, VBUserDefinedTypeValue from) when assignment.Kind is AssignmentKind.LSet:
                builder.AddFlags(FixedAssignmentSemanticFlags.UserDefinedTypeCopy);
                if (HoldsVariableLengthString(from))
                {
                    builder.AddFlags(FixedAssignmentSemanticFlags.SourceHoldsVariableLengthString);
                }

                if (HoldsVariableLengthString(target))
                {
                    builder.AddFlags(FixedAssignmentSemanticFlags.DestinationHoldsVariableLengthString);
                }

                if (HoldsMember(from, IsObject))
                {
                    builder.AddFlags(FixedAssignmentSemanticFlags.SourceHoldsObject);
                }

                if (HoldsMember(target, IsObject))
                {
                    builder.AddFlags(FixedAssignmentSemanticFlags.DestinationHoldsObject);
                }

                if (HoldsMember(from, IsVariant))
                {
                    builder.AddFlags(FixedAssignmentSemanticFlags.SourceHoldsVariant);
                }

                if (HoldsMember(target, IsVariant))
                {
                    builder.AddFlags(FixedAssignmentSemanticFlags.DestinationHoldsVariant);
                }
                break;

            case (VBStringValue, _):
                builder.AddFlags(FixedAssignmentSemanticFlags.StringTarget);
                break;

            default:
                builder.AddFlags(FixedAssignmentSemanticFlags.Failed);
                break;
        }

        return builder;
    }

    /// <summary>
    /// Evaluates an <c>LSet</c> or <c>RSet</c> statement over the current value of its target and the value of its source.
    /// </summary>
    /// <remarks>
    /// The result is the string the target is to be given, for the string form. The record form has no value to give: it copies the source
    /// over the target in place, and the result is that target.
    /// </remarks>
    public override RuntimeSemanticsEvaluationResult Evaluate(
        IRuntimeSession session,
        FixedAssignmentSemanticContext context,
        SyntaxNode node,
        params VBTypedValue[] inputs)
    {
        if (node is not AssignmentStatementNode assignment || inputs is not [var current, var source])
        {
            return RuntimeSemanticsEvaluationResult.InternalError();
        }

        // "The value type of <bound-variable-expression> MUST be String or a UDT" - a target holding anything
        // else is a type mismatch at run time, the static rule having already allowed String, Variant and UDT
        // through on the declared type alone.
        return (Unwrapped(current), Unwrapped(source)) switch
        {
            (VBUserDefinedTypeValue target, VBUserDefinedTypeValue from)
                when assignment.Kind is AssignmentKind.LSet => CopyRecord(session, assignment, from, target),

            (VBStringValue target, var from) => Fit(session, assignment, target, from),

            _ => RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                VBRuntimeErrorId.TypeMismatch, assignment.SourceLocation, $"{assignment.Kind} requires a String or a user-defined type")),
        };
    }

    // "The data in <expression>... is copied into <bound-variable-expression> variable" - bytes, not fields,
    // so that a copy between two differently-shaped records reinterprets rather than refusing. The target is
    // filled in place: a UDT has location identity, and LSet assigns no new one. How the data is copied is the implementation's, and RD-VBA's copy holds
    // what it copies as an assignment would: each object the target is given is a reference of its own, counted, and each one it held is let go of. Bytes
    // read as an object field that are the address of no object are an object that is not there: error 424. An object of a class-typed field is one Set
    // would give it, of the field's class or of a class that implements it, else error 13. Either error writes nothing.
    private RuntimeSemanticsEvaluationResult CopyRecord(
        IRuntimeSession session, AssignmentStatementNode assignment, VBUserDefinedTypeValue source, VBUserDefinedTypeValue target)
    {
        var before = ObjectReferences.HeldInRecord(target);
        var outcome = VBUserDefinedTypeImage.Copy(source, target, session.Storage,
            (instance, type) => SetCoercion.EvaluateSetCoercion(session, assignment.Value, new VBObjectValue(instance), type).IsSuccess);
        switch (outcome)
        {
            case VBRecordCopyOutcome.NoObjectAtAddress:
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                    VBRuntimeErrorId.ObjectRequired, assignment.SourceLocation, Exceptions.VBLSet_NoObjectAtAddress_Verbose));
            case VBRecordCopyOutcome.ObjectOfAnotherClass:
                return RuntimeSemanticsEvaluationResult.Error(VBRuntimeErrorInfo.For(
                    VBRuntimeErrorId.TypeMismatch, assignment.SourceLocation, Exceptions.VBLSet_ObjectOfAnotherClass_Verbose));
        }

        ObjectReferences.RebindRecord(session, target, before);

        // a record that holds an object copies the address of the object's interface, which is the session's own.
        if (source.TypeInfo is VBUserDefinedType type && LanguageCore.Flow.SessionAddressSites.HoldsAnObject(session.Symbols.Resolver, type))
        {
            Execution.External.Native.SessionTrustedLibraries.AddressGiven(session, "LSet");
        }

        return RuntimeSemanticsEvaluationResult.Success(target);
    }

    private RuntimeSemanticsEvaluationResult Fit(
        IRuntimeSession session, AssignmentStatementNode assignment, VBStringValue target, VBTypedValue source)
    {
        // "Let e be the data value of <expression> Let-coerced to declared type String."
        var coerced = LetCoercion.EvaluateLetCoercionSemantics(session.Symbols.Resolver, assignment.Value, new()
        {
            NodeId = assignment.Identity,
            SourceValue = source,
            DestinationTypeDesc = new(VBStringType.TypeInfo),
            Site = ConversionSite.StringStatement,
        });

        if (!coerced.IsSuccess)
        {
            return coerced.IsApplicable
                ? RuntimeSemanticsEvaluationResult.Error(coerced.ErrorInfo!)
                : RuntimeSemanticsEvaluationResult.InternalError();
        }

        var text = coerced.Result!.Handle.Value.BoxedValue as string ?? string.Empty;

        // "Let qLength be the number of characters in the data value of <bound-variable-expression>" - the
        // target's own current length, which is the whole point: neither statement resizes anything.
        var width = target.Length;
        var fitted = text.Length >= width
            // both statements truncate from the same end: "the initial qLength characters of e" for LSet, and
            // "the first qLength characters in <expression>" for RSet. Only the padding side differs.
            ? text[..width]
            : assignment.Kind is AssignmentKind.RSet
                ? text.PadLeft(width, Padding)
                : text.PadRight(width, Padding);

        return RuntimeSemanticsEvaluationResult.Success(new VBStringValue(fitted));
    }

    private static bool HoldsVariableLengthString(VBUserDefinedTypeValue record)
        => record.TypeInfo is VBUserDefinedType type && VBUserDefinedTypeImage.HoldsVariableLengthString(type);

    // a member of the record's type, at its top level, of the kind: MS-VBA's refusal of an LSet over a record that holds an object or a Variant was
    // observed for such a member, and a nested record's members, or an array's elements, are not looked at.
    private static bool HoldsMember(VBUserDefinedTypeValue record, Func<VBType, bool> kind)
        => record.TypeInfo is VBUserDefinedType type && type.Fields().Any(field => field.ResolvedType is { } declared && kind(declared));

    // Object, a class, or an interface, which is a class.
    private static bool IsObject(VBType type) => type is VBObjectType or VBClassType;

    private static bool IsVariant(VBType type) => type is VBVariantType;

    // a Variant target or source is one of the declared types the static rule admits, and what it holds is
    // what the runtime rule is about - so both sides are unwrapped before either is judged.
    private static VBTypedValue Unwrapped(VBTypedValue value)
    {
        while (value is VBVariantValue { TypedValue: { } wrapped })
        {
            value = wrapped;
        }

        return value;
    }
}
