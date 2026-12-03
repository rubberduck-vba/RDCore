using Microsoft.Extensions.Options;
using RDCore.SDK.Model.Errors;
using System.Text;

namespace RDCore.CLI.App.VerboseMessages;

/// <summary>
/// Words the details of a run-time error as the settings of <c>CLI.VerboseMessages</c> say: the message, the expression it was raised at, and the frames of
/// the operation, a let-coercion's as the type it was given and the type it was to have.
/// </summary>
public sealed class VerboseMessageFormatter(IOptions<VerboseMessageOptions> options)
{
    private readonly VerboseMessageOptions _options = options.Value;

    public string Format(VBErrorDetails details)
    {
        if (!_options.IsEnabled)
        {
            return string.Empty;
        }

        var builder = new StringBuilder()
            .WithIconIf(_options.ShowMessageIcon, _options.MessageIcon)
            .Append(details.Message);
        if (details.Expression is { } expression)
        {
            FormatExpression(builder, expression);
        }

        if (_options.StackTrace)
        {
            FormatStack(builder, details.Frames);
        }

        return builder.ToString();
    }

    private void FormatExpression(StringBuilder builder, VBErrorExpression expression)
        => builder
            .WithEnclosedIf(_options.ExpressionType, "[", sb => sb.Append(expression.Kind), "] ")
            .WithIconIf(_options.ExpressionSemanticId && _options.ShowSemanticIdIcon, _options.SemanticIdIcon)
            .WithConditional(_options.ExpressionSemanticId, expression.SemanticId)
            .WithConditional(_options.DocumentLocation, sb1 => sb1
            .WithIconIf(_options.ShowDocumentLocationIcon, _options.DocumentLocationIcon)
            .Append('L').Append(expression.Location.Range.Start.Line)
            .Append('C').Append(expression.Location.Range.Start.Character)
            .WithConditional(!expression.Location.Range.IsEmpty, sb2 => sb2.Append(" ..")
                .Append('L').Append(expression.Location.Range.End.Line)
                .Append('C').Append(expression.Location.Range.End.Character)));

    // the top frame is marked as the one the error was raised in; each frame below it is headed as the frames are.
    private void FormatStack(StringBuilder builder, IReadOnlyList<VBErrorFrame> stack)
    {
        builder
            .WithIconIf(_options.ShowStackTraceIcon, _options.StackTraceIcon)
            .Append(Resources.Verbose_FrameDetails);

        for (var index = 0; index < stack.Count; index++)
        {
            var frame = stack[index];
            builder
                .WithIndent(index == 0 ? _options.TopStackFrameMarker : _options.StackFrameMarker)
                .Append(index == 0 ? string.Empty : Resources.Verbose_FrameDetails)
                .WithWhitespace()
                .Append(frame.NodeId);
            FormatOperands(builder, frame);
        }
    }

    // a let-coercion's frame says the type it was given and the type it was to have, not enclosed in parentheses; any other frame, what it was given.
    private void FormatOperands(StringBuilder builder, VBErrorFrame frame)
    {
        var withValues = _options.ShowValues;
        if (frame.Coercion is { } coercion)
        {
            builder
                .WithEnclosedIf(withValues && coercion.Source.Value is not null, "[", coercion.Source.Value!, "]:")
                .Append(coercion.Source.TypeName)
                .Append(" -> ")
                .Append(coercion.DestinationTypeName);
            return;
        }

        // the values icon is shown whether the values are or not.
        builder.Append('(').WithIcon(_options.ValuesIcon, _options.ShowValuesIcon);
        for (var index = 0; index < frame.Inputs.Count; index++)
        {
            var input = frame.Inputs[index];
            builder
                .Append(index == 0 ? string.Empty : ", ")
                .WithEnclosedIf(withValues && input.Value is not null, "[", sb => sb.Append(input.Value), "]:")
                .Append(input.TypeName);
        }

        builder.Append(')');
    }
}
