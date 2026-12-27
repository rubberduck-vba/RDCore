using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Values.Runtime;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Collections.Immutable;
using System.Globalization;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution;

/// <summary>
/// <strong>MS-VBAL §5.4.5.9</strong> the <c>Write #</c> statement's output list.
/// </summary>
/// <remarks>
/// Not a variation on <see cref="PrintOutputEvaluator"/>, despite sharing the output-list grammar: what
/// <c>Write</c> produces is a <em>machine-readable</em> record that <c>Input #</c> reads back, so every value
/// is written in a form that survives the round trip. Strings are quoted, so a comma inside one is not
/// mistaken for a separator; numbers use <c>.</c> as the decimal separator whatever the locale, so a file
/// written in one region reads in another; and <c>True</c>, <c>Null</c>, an <c>Error</c> and a <c>Date</c>
/// each get a delimited spelling of their own, because none of them has an unambiguous plain text.
/// <para>
/// 👉 Those spellings — <c>#TRUE#</c>, <c>#NULL#</c>, <c>#yyyy-mm-dd hh:mm:ss#</c> — are not VBA source
/// syntax (<strong>§3.3</strong>'s <c>boolean-literal-identifier</c> is only <c>true</c>/<c>false</c>). They
/// exist for this file format and for the coercion that reads them back
/// (<strong>§5.5.1.2</strong> accepts <c>"#TRUE#"</c> case-sensitively).
/// </para>
/// </remarks>
/// <param name="Expressions">Evaluates each output expression.</param>
public sealed record class WriteOutputEvaluator(RuntimeExpressionEvaluator Expressions)
{
    /// <summary>
    /// VBA's date origin: serial <c>0</c>. A value on this date is a time of day and nothing more, and a
    /// value at midnight is a date and nothing more — which is what lets one spelling carry both.
    /// </summary>
    private static readonly DateTime DateOrigin = new(1899, 12, 30);

    /// <summary>
    /// Writes <paramref name="items"/> to <paramref name="output"/>.
    /// </summary>
    /// <param name="session">The session the expressions are evaluated against.</param>
    /// <param name="context">The evaluation context of the statement.</param>
    /// <param name="items">The output list, in source order.</param>
    /// <param name="output">Where the characters go.</param>
    /// <param name="clauses">Writes the <c>Spc(n)</c> and <c>Tab(n)</c> clauses, by the rules <c>Print #</c> writes them.</param>
    public RuntimeExecutionOutcome Execute(
        IRuntimeSession session, RuntimeEvaluationContext context,
        ImmutableArray<PrintOutputItemNode> items, IRuntimeOutput output, PrintOutputEvaluator clauses)
    {
        // whether the last thing written is a Spc or Tab clause, which a ';' then writes no comma after (observed in MS-VBA).
        var afterClause = false;
        for (var index = 0; index < items.Length; index++)
        {
            var item = items[index];
            if (item.Value is PrintSpcClauseNode or PrintTabClauseNode)
            {
                // a bare Tab is a comma in a record, and no move to a print zone.
                if (item.Value is PrintTabClauseNode { Column: null })
                {
                    output.Write(",");
                }
                else if (clauses.WriteClause(session, context, item.Value, output) is { } clauseFailure)
                {
                    return clauseFailure;
                }

                afterClause = true;
            }
            else if (item.Value is not null)
            {
                afterClause = false;
                var evaluated = Expressions.Evaluate(session, item.Value, context);
                if (!evaluated.IsSuccess)
                {
                    return evaluated.IsInternalError
                        ? RuntimeExecutionOutcome.InternalError
                        : RuntimeExecutionOutcome.Error(evaluated.ErrorInfo!);
                }

                // an object is written as what it stands for, as Print # prints it: let-coerced to a String, and quoted as one (observed in MS-VBA).
                var written = evaluated.Result!;
                if (Unwrapped(written) is VBObjectValue)
                {
                    var read = ObjectDefaultMember.ValueOf(session, written);
                    // a default member that had no answer (an End or a Stop in it) raised nothing: the statement fails as the call did.
                    if (!read.IsSuccess)
                    {
                        return read.IsInternalError ? RuntimeExecutionOutcome.InternalError : RuntimeExecutionOutcome.Error(read.ErrorInfo!);
                    }

                    var text = ValueConversions.ToText(read.Result!, session.Environment.Culture, session.Environment.Regional);
                    if (!text.IsSuccess || text.Value is not VBStringValue converted)
                    {
                        return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.TypeMismatch, item.Value.SourceLocation,
                            "What the object stands for cannot be written as text."));
                    }

                    written = converted;
                }

                // a Date is written as the day it is; one that is no day, which only its bytes can make, is error 5, as Print # of it is (ValueConversions.TryMomentOf).
                if (Unwrapped(written) is VBDateValue date && !ValueConversions.TryMomentOf(date, out _))
                {
                    return RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(VBRuntimeErrorId.InvalidProcedureCallOrArgument, item.Value.SourceLocation,
                        "A Date that is no day from January 1, 100 to December 31, 9999 is written as none."));
                }

                output.Write(OutputString(written));

                // a value the next value follows with nothing between them (`Write #1, 1 2`) is followed by a comma all the same: a missing
                // <char-position> is an implicit ';', and every value but the last of the record has its comma.
                if (item.Separator is null && index + 1 < items.Length && items[index + 1].Value is not null)
                {
                    output.Write(",");
                }
            }

            // a char-position between two values is an <output-item> of its own (the grammar's `outputItem :
            // charPosition` alternative), so `Write #1, "a", "b"` is three items and the comma is one of them.
            // Both ',' and ';' write a comma, because a Write record is comma-separated whichever the source
            // used - the separator only decides whether the record ends here (below). The exception is a ';' after a
            // Spc or Tab clause, which writes nothing.
            if (item.Separator is "," or ";")
            {
                if (!afterClause || item.Separator == ",")
                {
                    output.Write(",");
                }

                afterClause = false;
            }
        }

        // "If the <char-position> of the last <output-item> is neither a ',' nor an explicitly occurring ';'
        // the implementation-defined line termination sequence is output" - so either separator holds the
        // record open, exactly as it does for Print.
        if (items.IsDefaultOrEmpty || items[^1].Separator is not ("," or ";"))
        {
            output.WriteLine();
        }

        return RuntimeExecutionOutcome.Next;
    }

    // MS-VBAL 5.4.5.9's own "output string value of an <output-expression>" rules, in the order it gives them.
    private string OutputString(VBTypedValue value) => Unwrapped(value) switch
    {
        VBBooleanValue boolean => IsTrue(boolean) ? "#TRUE#" : "#FALSE#",
        VBNullValue => "#NULL#",
        VBErrorValue error => $"#ERROR {Number(error)}#",
        VBStringValue text => $"\"{Text(text)}\"",
        VBDateValue date => DateString(date),
        // "any numeric data value other than a Date... Let-coerced to String ignoring any implementation
        // dependent locale setting and using '.' as the decimal separator" - a record written under one set of
        // regional settings has to read under another.
        VBNumericTypedValue number => Invariant(number),
        // "Otherwise, the output string is... Let-coerced to String with the data value of the string
        // surrounded with double quote characters."
        var other => $"\"{Coerced(other)}\"",
    };

    // "#yyyy-mm-dd hh:mm:ss#. Hours are specified in 24-hour form." A value at the origin date is a time and
    // nothing more; a value at midnight is a date and nothing more; the origin at midnight is a date.
    // The spelling is the specification's, like the '.' of a number: in a custom format ':' is the time separator of
    // the formatting culture and the year is its calendar's, so the thread's culture would write th-TH's 2563 for
    // 2020 - which Input # then reads back, invariantly, as another date.
    private static string DateString(VBDateValue value)
    {
        var moment = DateTime.FromOADate(Convert.ToDouble(value.Handle.Value.BoxedValue));
        var isOriginDate = moment.Date == DateOrigin;
        var isMidnight = moment.TimeOfDay == TimeSpan.Zero;

        return (isOriginDate, isMidnight) switch
        {
            (true, true) => $"#{DateOrigin.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}#",
            (true, false) => $"#{moment.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}#",
            (false, true) => $"#{moment.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}#",
            _ => $"#{moment.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}#",
        };
    }

    // a Variant's own wrapped value is what is written; the wrapper never is. Neither its TypeInfo, which
    // mirrors what it wraps, nor its storage, which boxes the wrapped value's managed value and not the typed
    // value, says what is in hand - TypedValue does, through as many Variants as it takes.
    private static VBTypedValue Unwrapped(VBTypedValue value)
    {
        while (value is VBVariantValue { TypedValue: var wrapped })
        {
            value = wrapped;
        }

        return value;
    }

    private static bool IsTrue(VBBooleanValue value) => Convert.ToBoolean(value.Handle.Value.BoxedValue);

    private static int Number(VBErrorValue value) => Convert.ToInt32(value.Handle.Value.BoxedValue);

    private static string Text(VBStringValue value) => value.Handle.Value.BoxedValue as string ?? string.Empty;

    // MS-VBA writes a number between -1 and 1 without the zero before its decimal point, as Str does: 0.5 is .5 and -0.25 is -.25 (RD-VBAL §5.4.5.9,
    // observed in Excel).
    private static string Invariant(VBNumericTypedValue value)
        => ValueConversions.ToText(value, CultureInfo.InvariantCulture).Value is VBStringValue text
            ? StdLib.StdConversion.WithoutLeadingZero(text.Value)
            : string.Empty;

    private string Coerced(VBTypedValue value) => value.Handle.Value.BoxedValue?.ToString() ?? string.Empty;
}
