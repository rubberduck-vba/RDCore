using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.LetCoercion;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Expressions;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Model.Values.Meta;
using RDCore.SDK.Runtime.Abstract.Execution;
using RDCore.SDK.Runtime.Shared;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using System.Collections.Immutable;

namespace RDCore.Runtime.Execution;

/// <summary>
/// Writes an output list to the session's output (<strong>MS-VBAL §5.4.5.8</strong> and its
/// <strong>§5.4.5.8.1</strong> output-list grammar).
/// </summary>
/// <remarks>
/// The spec writes these rules against a file number and a <em>current line position</em>, and they
/// are the same rules whether the destination is a file or the <c>Immediate</c> window — which is
/// why the position belongs to <see cref="IRuntimeOutput"/> and the formatting belongs here. The
/// clauses that only exist because a file has a maximum line length (wrapping mid-string, the
/// <c>Spc</c>/<c>Tab</c> modulo cases) do not apply to a session's output, which has none.
/// </remarks>
/// <param name="expressionEvaluator">Evaluates each output expression.</param>
/// <param name="letCoercion">Let-coerces an evaluated value to <c>String</c> per the output-string rules, and a <c>Spc</c>/<c>Tab</c> count to <c>Long</c>.</param>
public sealed class PrintOutputEvaluator(
    RuntimeExpressionEvaluator expressionEvaluator,
    ILetCoercionRuntimeSemanticsProvider letCoercion)
{
    /// <summary>
    /// The width of a print zone (<strong>MS-VBAL §5.4.5</strong>: "divided into a sequence of
    /// fourteen-character wide print zones").
    /// </summary>
    private const int PrintZoneWidth = 14;

    /// <summary>
    /// Writes <paramref name="items"/> to <paramref name="session"/>'s output.
    /// </summary>
    /// <param name="session">The session whose output is written to.</param>
    /// <param name="context">The runtime context each output expression is evaluated against.</param>
    /// <param name="items">The output list, in source order; empty writes a blank line.</param>
    /// <param name="target">The output written to instead of the session's: a file channel's.</param>
    public RuntimeExecutionOutcome Execute(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<PrintOutputItemNode> items,
        IRuntimeOutput? target = null)
        // MS-VBAL 5.4.5.8's rules are the same wherever the output is aimed - the session's own for
        // Debug.Print, a file channel for Print #. Only the target differs, so only the target is a parameter.
        => Print(session, context, items, new OutputSink(target ?? session.Output));

    /// <summary>
    /// Evaluates <paramref name="items"/> into the parts an object's <c>Print</c> method prints, which lays them out itself.
    /// </summary>
    /// <param name="session">The session the output expressions are evaluated in.</param>
    /// <param name="context">The runtime context each output expression is evaluated against.</param>
    /// <param name="items">The output list, in source order.</param>
    /// <param name="printed">The parts, and whether the output ends the line; empty when an item raised an error.</param>
    /// <returns>The outcome of the evaluation: the error of the first item that raised one.</returns>
    public RuntimeExecutionOutcome Collect(
        IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<PrintOutputItemNode> items, out PrintedOutput printed)
    {
        var parts = new PartsSink();
        var outcome = Print(session, context, items, parts);
        printed = outcome == RuntimeExecutionOutcome.Next ? new PrintedOutput([.. parts.Parts], parts.EndsLine) : new PrintedOutput([], EndsLine: false);
        return outcome;
    }

    private RuntimeExecutionOutcome Print(IRuntimeSession session, RuntimeEvaluationContext context, ImmutableArray<PrintOutputItemNode> items, IPrintSink sink)
    {
        if (items.IsEmpty)
        {
            // "If <output-list> is not present, the line termination sequence ... is written".
            sink.EndLine();
            return RuntimeExecutionOutcome.Next;
        }

        foreach (var item in items)
        {
            if (WriteItem(session, context, sink, item) is { } failed)
            {
                return failed;
            }
        }

        // "If the <char-position> of the last <output-item> is neither a ',' or an explicitly
        // occurring ';' the ... line termination sequence is output" — so either separator leaves the
        // line open for whatever prints next.
        if (items[^1].Separator is null)
        {
            sink.EndLine();
        }

        return RuntimeExecutionOutcome.Next;
    }

    // returns null when the item was written, or the outcome that stopped it.
    private RuntimeExecutionOutcome? WriteItem(IRuntimeSession session, RuntimeEvaluationContext context, IPrintSink sink, PrintOutputItemNode item)
    {
        switch (item.Value)
        {
            case null:
                // a bare separator: nothing is printed before the column move below.
                break;

            case PrintSpcClauseNode or PrintTabClauseNode:
                if (ApplyClause(session, context, sink, item.Value) is { } clauseFailure)
                {
                    return clauseFailure;
                }
                break;

            default:
                var result = expressionEvaluator.Evaluate(session, item.Value, context);
                if (!result.IsSuccess)
                {
                    return result.IsInternalError
                        ? RuntimeExecutionOutcome.InternalError
                        : RuntimeExecutionOutcome.Error(result.ErrorInfo!);
                }

                var text = ToOutputString(session, item.Value, result.Result!);
                if (!text.IsSuccess)
                {
                    return text.IsInternalError
                        ? RuntimeExecutionOutcome.InternalError
                        : RuntimeExecutionOutcome.Error(text.ErrorInfo!);
                }
                sink.Text(((VBStringValue)text.Result!).Value);
                break;
        }

        if (item.Separator == ",")
        {
            sink.NextZone();
        }

        return null;
    }

    /// <summary>
    /// Writes a <c>Spc(n)</c> or <c>Tab</c> clause to <paramref name="output"/>, for an output list that is not <c>Print</c>'s: <c>Write #</c>'s.
    /// </summary>
    /// <returns><c>null</c> when the clause was written, or the outcome of the count that raised an error.</returns>
    internal RuntimeExecutionOutcome? WriteClause(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode clause, IRuntimeOutput output)
        => ApplyClause(session, context, new OutputSink(output), clause);

    // a Spc or Tab clause: null when it was applied, or the outcome that stopped it.
    private RuntimeExecutionOutcome? ApplyClause(IRuntimeSession session, RuntimeEvaluationContext context, IPrintSink sink, ExpressionNode clause)
    {
        switch (clause)
        {
            case PrintSpcClauseNode spc:
                var spaces = Evaluate(session, context, spc.Count);
                if (spaces.Outcome is { } spcFailure)
                {
                    return spcFailure;
                }
                sink.Spaces(Math.Max(0, spaces.Count));
                break;

            case PrintTabClauseNode { Column: null }:
                // bare Tab: "advanced to the next print zone ... until (current line position modulo 14) equals 1".
                sink.NextZone();
                break;

            case PrintTabClauseNode tab:
                var column = Evaluate(session, context, tab.Column!);
                if (column.Outcome is { } tabFailure)
                {
                    return tabFailure;
                }
                sink.Tab(column.Count);
                break;
        }

        return null;
    }

    // where the items of an output list go: an output the rules lay them out on, or the parts an object lays out itself.
    private interface IPrintSink
    {
        void Text(string text);

        void Spaces(int count);

        void Tab(int column);

        void NextZone();

        void EndLine();
    }

    private sealed class OutputSink(IRuntimeOutput output) : IPrintSink
    {
        public void Text(string text) => output.Write(text);

        public void Spaces(int count) => output.Write(new string(' ', count));

        // A column below 1 is column 1. A new line is started only when the column is before the current line position: at the position, nothing is
        // written, as MS-VBA does, where MS-VBAL 5.4.5.8 says "less than or equal to" (RD-VBAL §5.4.5.8, observed in Excel). Then pad out to the column.
        public void Tab(int column)
        {
            column = Math.Max(1, column);
            if (column < output.LinePosition)
            {
                output.WriteLine();
            }
            output.Write(new string(' ', Math.Max(0, column - output.LinePosition)));
        }

        // "outputting space characters until (current line position modulo 14) equals 1. ... Note that the
        // print zone is advanced even if the current file-pointer-position is already at the beginning of
        // a print zone": a zone boundary always moves a whole zone on.
        public void NextZone()
        {
            var column = output.LinePosition - 1;
            output.Write(new string(' ', PrintZoneWidth - (column % PrintZoneWidth)));
        }

        public void EndLine() => output.WriteLine();
    }

    private sealed class PartsSink : IPrintSink
    {
        public List<PrintedPart> Parts { get; } = [];

        public bool EndsLine { get; private set; }

        public void Text(string text) => Parts.Add(new(PrintedPartKind.Text, text));

        public void Spaces(int count) => Parts.Add(new(PrintedPartKind.Spc, Count: count));

        public void Tab(int column) => Parts.Add(new(PrintedPartKind.Tab, Count: column));

        public void NextZone() => Parts.Add(new(PrintedPartKind.Tab));

        public void EndLine() => EndsLine = true;
    }

    /// <summary>
    /// The output string of an output expression, as a <c>String</c> value, per <strong>MS-VBAL §5.4.5.8</strong>'s own list of
    /// cases; or the error of the let-coercion that could not make one.
    /// </summary>
    private RuntimeSemanticsEvaluationResult ToOutputString(IRuntimeSession session, ExpressionNode expression, VBTypedValue value)
    {
        // a Variant's own wrapped value is what is printed; the wrapper never is.
        while (value is VBVariantValue { TypedValue: var wrapped })
        {
            value = wrapped;
        }

        return value switch
        {
            VBBooleanValue boolean => Text(boolean.Value.StoredValue != 0 ? "True" : "False"),
            VBNullValue => Text("Null"),
            // "the output string is 'Error ' followed by the error code Let-coerced to String".
            VBErrorValue error => Text($"Error {error.Value}"),
            // an object is printed as the data value of its default member (MS-VBAL §5.6.2.2).
            VBObjectValue => DataValueOf(session, expression, value),
            // a Date is numeric but is excluded from the space-padded numeric case by name.
            VBDateValue => Coerce(session, expression, value, VBStringType.TypeInfo),
            // "with a space character inserted as the first and the last character of the String".
            VBNumericTypedValue => Padded(Coerce(session, expression, value, VBStringType.TypeInfo)),
            _ => Coerce(session, expression, value, VBStringType.TypeInfo),
        };
    }

    // what an object stands for where a value is wanted, read as a function of the library reads its argument: Nothing is error 91, and an object whose default
    // member takes an argument (a Collection) error 450 - for Debug.Print, Print # and Write # alike (MS-VBA, observed in Excel).
    private RuntimeSemanticsEvaluationResult DataValueOf(IRuntimeSession session, ExpressionNode expression, VBTypedValue value)
    {
        var data = ObjectDefaultMember.ValueOf(session, value);
        return data.IsSuccess ? ToOutputString(session, expression, data.Result!) : data;
    }

    private static RuntimeSemanticsEvaluationResult Padded(RuntimeSemanticsEvaluationResult number)
        => number is { IsSuccess: true, Result: VBStringValue text } ? Text(OutputStringOfNumber(text.Value)) : number;

    /// <summary>
    /// The output string of a number (<strong>MS-VBAL §5.4.5.8</strong>): its text with a space on each side. The first space is where a positive number's
    /// sign would be, and a negative number's sign takes it: -1 is printed <c>"-1 "</c> (RD-VBAL §5.4.5.8, observed in Excel).
    /// </summary>
    /// <param name="number">The number let-coerced to <c>String</c>.</param>
    /// <returns>The text written.</returns>
    public static string OutputStringOfNumber(string number) => number.StartsWith('-') ? $"{number} " : $" {number} ";

    private static RuntimeSemanticsEvaluationResult Text(string text) => RuntimeSemanticsEvaluationResult.Success(new VBStringValue(text));

    private RuntimeSemanticsEvaluationResult Coerce(IRuntimeSession session, ExpressionNode expression, VBTypedValue value, VBType destination)
    {
        var frame = new LetCoercionStackFrame(expression.Identity, InputIndex.CoercionSourceValue, value, new VBTypeDescValue(destination), ConversionSite.PrintItem);
        var result = letCoercion.EvaluateLetCoercionSemantics(session.Symbols.Resolver, expression, frame);
        return result.IsSuccess
            ? RuntimeSemanticsEvaluationResult.Success(result.Result!)
            : RuntimeSemanticsEvaluationResult.Error(result.ErrorInfo!);
    }

    // a Spc/Tab count: evaluated, then Let-coerced to Long so a Variant or a Double argument works.
    private (int Count, RuntimeExecutionOutcome? Outcome) Evaluate(IRuntimeSession session, RuntimeEvaluationContext context, ExpressionNode expression)
    {
        var result = expressionEvaluator.Evaluate(session, expression, context);
        if (!result.IsSuccess)
        {
            return (0, result.IsInternalError
                ? RuntimeExecutionOutcome.InternalError
                : RuntimeExecutionOutcome.Error(result.ErrorInfo!));
        }

        var frame = new LetCoercionStackFrame(expression.Identity, InputIndex.CoercionSourceValue, result.Result!, new VBTypeDescValue(VBLongType.TypeInfo), ConversionSite.PrintItem);
        var coerced = letCoercion.EvaluateLetCoercionSemantics(session.Symbols.Resolver, expression, frame);

        return coerced is { IsSuccess: true, Result: VBLongValue count }
            ? (count.Value, null)
            : (0, RuntimeExecutionOutcome.Error(coerced.ErrorInfo!));
    }
}
