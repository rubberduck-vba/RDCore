using RDCore.Runtime.Semantics;
using RDCore.Runtime.Semantics.Conversion;
using RDCore.Runtime.Semantics.Statements;
using RDCore.SDK.Model.AST.Abstract;
using RDCore.SDK.Model.AST.Statements;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Abstract.Execution;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Runtime.Execution;

/// <summary>
/// <strong>MS-VBAL §5.4.5.10</strong> the <c>Input #</c> statement's input list — the reading half of
/// <see cref="WriteOutputEvaluator"/>.
/// </summary>
/// <remarks>
/// Every spelling <c>Write #</c> produces is read back here, which is the point of the pair: a record written
/// by one is the record read by the other. What makes the statement unusual is that <em>how much it reads
/// depends on what it is reading into</em> — a <c>String</c> variable takes everything up to the next
/// separator, a numeric variable the number the field starts with (<see cref="InputNumber"/>), a <c>Date</c>
/// variable insists on a <c>#</c>-delimited field, and a quoted field read into
/// something that is neither <c>String</c> nor <c>Variant</c> yields that type's default value rather than an
/// error. So the declared type of each variable is resolved before its field is read, not after.
/// </remarks>
/// <param name="Assignments">Resolves each variable and Let-assigns the value read into it.</param>
public sealed record class InputListEvaluator(LetAssignmentEvaluator Assignments)
{
    private const char Quote = '"';
    private const char Delimiter = '#';
    private const char Separator = ',';

    /// <summary>The <c>Write #</c> spelling of <c>True</c>, which is the only text that reads as it.</summary>
    private const string True = "#TRUE#";
    private const string False = "#FALSE#";
    private const string Null = "#NULL#";
    private const string Error = "#ERROR ";

    /// <summary>
    /// How a field was delimited in the file, which decides what the characters in it mean.
    /// </summary>
    private enum FieldKind
    {
        /// <summary>
        /// Up to the next separator: text that was written unquoted.
        /// </summary>
        Bare,

        /// <summary>
        /// Written unquoted and read as a number: the field's value, or the error it is to the variable's type.
        /// </summary>
        Number,

        /// <summary>Between two <c>"</c>: a string, whatever it contains.</summary>
        Quoted,

        /// <summary>
        /// Starts with a <c>#</c>: <c>#TRUE#</c>, <c>#NULL#</c>, <c>#ERROR n#</c>, a date, or text. Its text has the <c>#</c> signs.
        /// </summary>
        Delimited,
    }

    private readonly record struct Field(FieldKind Kind, string Text, VBTypedValue? Value = null, VBRuntimeErrorId? Error = null);

    /// <summary>
    /// Reads one field per variable in <paramref name="variables"/> and Let-assigns each.
    /// </summary>
    /// <param name="session">The session the variables are resolved against.</param>
    /// <param name="context">The evaluation context of the statement.</param>
    /// <param name="statement">The statement, for the location of an error it raises.</param>
    /// <param name="variables">The input list, in source order.</param>
    /// <param name="input">The channel the fields are read from.</param>
    public RuntimeExecutionOutcome Execute(
        IRuntimeSession session, RuntimeEvaluationContext context, StatementNode statement,
        IReadOnlyList<ExpressionNode> variables, IFileChannelInput input)
    {
        // every target is resolved, left to right, before the first item is read (LetAssignmentEvaluator.ResolveTarget).
        var resolved = new List<RuntimeExpressionEvaluator.EvaluatedSubscripts>?[variables.Count];
        // an item of an object is read here, as the other targets are resolved, and what is read from the file for it is dropped.
        var dropped = new bool[variables.Count];
        for (var i = 0; i < variables.Count; i++)
        {
            if (Assignments.TryReadAnItemOfAnObject(session, context, variables[i], out var unread))
            {
                if (unread is { } failed)
                {
                    return failed;
                }

                dropped[i] = true;
                continue;
            }

            if (Assignments.ResolveTarget(session, context, variables[i], out resolved[i]) is { } unresolved)
            {
                return unresolved;
            }
        }

        // "Each <input-variable> defined in <input-list> is processed in the order specified" - and the last
        // assignment to the same underlying variable is the one that sticks, which falls out of doing them in
        // order rather than needing a rule of its own.
        for (var i = 0; i < variables.Count; i++)
        {
            var variable = variables[i];
            var declaredType = dropped[i] ? VBVariantType.TypeInfo : Assignments.DeclaredTypeOfTarget(session, context, variable);

            // "If one of the operations described in this section causes more characters to be read from the
            // file but file-pointer-position is already pointing at the last character in the file, then an
            // 'Input past end of file' error is raised."
            if (!TryReadField(input, declaredType, out var field))
            {
                return Failed(VBRuntimeErrorId.InputPastEndOfFile, statement, $"reading into a {declaredType.Name} variable");
            }

            if (!TryValueOf(field, declaredType, session, out var value))
            {
                // error 13 for a field that starts with a # and holds no value of the variable's type (recorded in Excel), and 6 for a Date variable whose field
                // starts with anything else; or what a number is to the variable's type.
                return Failed(field.Error ?? (field.Kind is FieldKind.Delimited ? VBRuntimeErrorId.TypeMismatch : VBRuntimeErrorId.Overflow), statement,
                    $"{field.Text} is not a {declaredType.Name} field");
            }

            if (dropped[i])
            {
                continue;
            }

            var outcome = Assignments.AssignResolved(session, context, statement, variable, resolved[i], variable, value!);
            if (outcome.Kind is not RuntimeExecutionOutcomeKind.Next)
            {
                return outcome;
            }
        }

        return RuntimeExecutionOutcome.Next;
    }

    // "Characters are read using the file number value until a non-whitespace character is encountered. These
    // whitespace characters are discarded" - except a line end, which ends an empty item, as in MS-VBA. A list still
    // spans several records, because each item takes the line end after it (EndItem).
    private static bool TryReadField(IFileChannelInput input, VBType declaredType, out Field field)
    {
        field = default;
        while (input.Peek() is var peeked && peeked >= 0 && peeked is not ('\r' or '\n') && char.IsWhiteSpace((char)peeked))
        {
            input.Read();
        }

        if (input.IsEndOfFile)
        {
            return false;
        }

        field = input.Peek() switch
        {
            Quote => new(FieldKind.Quoted, ReadUntil(input, Quote)),
            // a String variable takes "all characters read from the file until a ',' is encountered", so a
            // field it reads is never #-delimited - `Input #1, s` on `#TRUE#` assigns the text "#TRUE#".
            // To any other type it ends there too, even at a comma between two # (recorded in Excel).
            Delimiter when !IsTextual(declaredType) => new(FieldKind.Delimited, ReadBare(input).Trim()),
            _ when NumericTypeOf(declaredType) is var numeric && (numeric is not null || declaredType.Equals(VBVariantType.TypeInfo))
                => ReadNumberOrText(input, declaredType, numeric),
            _ when declaredType.Equals(VBBooleanType.TypeInfo) => ReadNumberOrFalse(input),
            _ => new(FieldKind.Bare, ReadBare(input).Trim()),
        };

        EndItem(input);
        return true;
    }

    // consumes the opening delimiter, the characters up to the closing one, and the closing one.
    private static string ReadUntil(IFileChannelInput input, char delimiter)
    {
        input.Read();
        var text = new StringBuilder();
        while (input.Read() is var next && next >= 0 && next != delimiter)
        {
            text.Append((char)next);
        }

        return text.ToString();
    }

    // "the sequence of characters is a concatenation of all characters read from the file until a ',' is
    // encountered" - and until the end of the record too, because that is where Write # put the end of the
    // last field of one, and a record has to read back as the fields it was written from.
    private static string ReadBare(IFileChannelInput input, bool toABlank = false)
    {
        var text = new StringBuilder();
        while (input.Peek() is var peeked && peeked >= 0 && peeked != Separator && peeked is not ('\r' or '\n')
            && !(toABlank && peeked is ' ' or '\t'))
        {
            text.Append((char)input.Read());
        }

        return text.ToString();
    }

    // a bare item read into a numeric variable or a Variant, as MS-VBA reads it (recorded in Excel): the number it starts with. The item ends at its first
    // blank, and what follows the number up to there is dropped. An item that starts with no number is the default value of a numeric type; to a Variant it
    // is text, as is a number that no type holds, and it goes on to the comma or the line end.
    private static Field ReadNumberOrText(IFileChannelInput input, VBType declaredType, VBNumericType? numeric)
    {
        var start = ReadBare(input, toABlank: true);
        var number = InputNumber.Read(start, numeric);
        if (numeric is null && number is not { IsSuccess: true })
        {
            return new(FieldKind.Bare, (start + ReadBare(input)).Trim());
        }

        return number is { } read
            ? new(FieldKind.Number, start, read.Value, read.Error)
            : new(FieldKind.Number, start, declaredType.DefaultValue);
    }

    // a bare item read into a Boolean: all of its text up to the comma or the line end, and the number it starts with, if any.
    private static Field ReadNumberOrFalse(IFileChannelInput input)
    {
        var text = ReadBare(input).Trim();
        return InputNumber.Read(text, VBBooleanType.TypeInfo) is { } number
            ? new(FieldKind.Number, text, number.Value, number.Error)
            : new(FieldKind.Bare, text);
    }

    // the numeric type a variable holds: an enumeration's is Long, and a LongPtr's the type it is an alias of. Null for a type that is not numeric.
    private static VBNumericType? NumericTypeOf(VBType declaredType)
        => IntrinsicVBTypes.AliasedTypeOf(VBEnumType.AsDeclaredType(declaredType)) as VBNumericType;

    // what belongs to the item just read rather than to the next: the spaces and tabs, then either a comma, and nothing after it, or the line
    // end: CR LF, CR or LF.
    private static void EndItem(IFileChannelInput input)
    {
        while (input.Peek() is ' ' or '\t')
        {
            input.Read();
        }

        if (input.Peek() == Separator)
        {
            input.Read();
        }
        else if (input.Peek() is '\r' or '\n')
        {
            input.ReadLine();
        }
    }

    // the declared types a field is assigned to as text rather than being read for a value. Fixed-length
    // String is one of them, VBFixedStringType being a VBStringType.
    private static bool IsTextual(VBType declaredType) => declaredType is VBStringType;

    private static bool TryValueOf(Field field, VBType declaredType, IRuntimeSession session, out VBTypedValue? value)
    {
        value = null;
        if (IsTextual(declaredType))
        {
            // a String variable is assigned the characters, whatever they look like.
            value = new VBStringValue(field.Text);
            return true;
        }

        if (field.Kind is FieldKind.Number)
        {
            value = field.Value;
            return value is not null;
        }

        // an empty item gives every other type its default value, a Date included.
        if (field is { Kind: FieldKind.Bare, Text.Length: 0 })
        {
            value = declaredType.DefaultValue;
            return true;
        }

        if (declaredType.Equals(VBBooleanType.TypeInfo))
        {
            // "it is assigned the value false, unless the sequence of characters read are '#TRUE#'": a number is read before (ReadNumberOrFalse).
            // A field that starts with a # and is neither #TRUE# nor #FALSE# is an error instead (recorded in Excel).
            if (field.Kind is FieldKind.Delimited && field.Text is not (True or False))
            {
                return false;
            }

            value = field.Kind is FieldKind.Delimited && field.Text == True
                ? VBBooleanValue.True
                : VBBooleanValue.False;
            return true;
        }

        if (declaredType.Equals(VBDateType.TypeInfo))
        {
            // "If the first character at file-pointer-position is not '#', then error 6 ('Overflow') is
            // generated" - so a Date variable takes a delimited field and nothing else.
            if (field.Kind is not FieldKind.Delimited || !TryReadDate(field.Text, session, out var date))
            {
                return false;
            }

            value = date;
            return true;
        }

        value = field.Kind switch
        {
            // "If the sequence of characters is surrounded by DQUOTEs and the declared type of
            // <input-variable> is not String or Variant, then <input-variable> is set to its default value."
            FieldKind.Quoted when !declaredType.Equals(VBVariantType.TypeInfo) => declaredType.DefaultValue,
            FieldKind.Quoted => new VBStringValue(field.Text),
            // a number takes no value from a field that starts with a #, a date included (recorded in Excel).
            FieldKind.Delimited when NumericTypeOf(declaredType) is not null => declaredType.DefaultValue,
            FieldKind.Delimited => DelimitedValue(field.Text, session),
            // text, to a Variant.
            _ => new VBStringValue(field.Text),
        };

        return true;
    }

    // the delimited spellings Write # emits, read back as the values they were written from, and any other date.
    private static VBTypedValue DelimitedValue(string text, IRuntimeSession session) => text switch
    {
        True => VBBooleanValue.True,
        False => VBBooleanValue.False,
        // "If the sequence of characters read from the file are '#NULL#' then the Null value is Let-coerced
        // into <input-variable>."
        Null => VBNullValue.Null,
        // "If the sequence of characters read from the file are '#ERROR ' followed by a number followed by a
        // '#' then the error number value is Let-coerced into <input-variable>."
        _ when text.StartsWith(Error, StringComparison.Ordinal)
            && text.EndsWith(Delimiter)
            && int.TryParse(text[Error.Length..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            => new VBErrorValue(number),
        _ when TryReadDate(text, session, out var date) => date,
        // a field that spells none of those is text, with its # signs.
        _ => new VBStringValue(text),
    };

    // the date or time between two # signs, read as IsDate reads a String, by the session's regional settings and in the session's year. A number alone, which
    // CDate takes as a serial, is text here (recorded in Excel).
    private static bool TryReadDate(string text, IRuntimeSession session, [NotNullWhen(true)] out VBDateValue? date)
    {
        date = null;
        return text is [Delimiter, .. var written, Delimiter]
            && ValueConversions.TryInterpretDate(written, out date, session.Environment.Regional, session.Clock.Now.Year);
    }

    private static RuntimeExecutionOutcome Failed(VBRuntimeErrorId error, StatementNode statement, string detail)
        => RuntimeExecutionOutcome.Error(VBRuntimeErrorInfo.For(error, statement.SourceLocation, detail));
}
