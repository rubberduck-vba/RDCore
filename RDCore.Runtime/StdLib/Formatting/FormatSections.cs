namespace RDCore.Runtime.StdLib.Formatting;

/// <summary>
/// What a section of a user-defined format is a format of, by the characters it uses outside its literals.
/// </summary>
internal enum FormatSectionKind
{
    /// <summary>Nothing but literals.</summary>
    Literal,

    /// <summary>A number: a digit placeholder, a decimal or thousand separator, a percentage, a scientific exponent.</summary>
    Number,

    /// <summary>A date or a time: any date or time symbol.</summary>
    Date,

    /// <summary>A string: a character placeholder (<c>@</c>, <c>&amp;</c>), a case (<c>&lt;</c>, <c>&gt;</c>) or a fill order (<c>!</c>).</summary>
    Text,
}

/// <summary>A section of a user-defined format: where it is in the format.</summary>
internal readonly record struct FormatSection(int Start, int Length)
{
    public bool IsEmpty => Length == 0;

    public ReadOnlySpan<char> Of(ReadOnlySpan<char> format) => format.Slice(Start, Length);
}

/// <summary>
/// The sections of a user-defined format, and its literals: <c>"ABC"</c> displays what is between the quotes, and <c>\</c> the
/// character after it, whatever either would otherwise mean.
/// </summary>
internal static class FormatSections
{
    /// <summary>A format has at most four sections: positive, negative, zero, and Null or Empty; a string format has two.</summary>
    public const int Most = 4;

    /// <summary>
    /// Reads a literal at <paramref name="index"/>, if one begins there, and moves past it: a quoted run (to the end of the section if
    /// its closing quote is missing), or the character after a backslash (nothing after a backslash that ends the section).
    /// </summary>
    public static bool TryReadLiteral(ReadOnlySpan<char> section, ref int index, out ReadOnlySpan<char> literal)
    {
        switch (section[index])
        {
            case '"':
                var rest = section[(index + 1)..];
                var length = rest.IndexOf('"');
                literal = length < 0 ? rest : rest[..length];
                index += length < 0 ? 1 + rest.Length : 2 + length;
                return true;
            case '\\':
                literal = index + 1 < section.Length ? section.Slice(index + 1, 1) : [];
                index += 1 + literal.Length;
                return true;
            default:
                literal = default;
                return false;
        }
    }

    /// <summary>
    /// Splits <paramref name="format"/> at each semicolon outside a literal, into at most <see cref="Most"/> sections, and gives how many
    /// there are. 👉 A semicolon after the fourth section ends it, and what follows is no section.
    /// </summary>
    /// <param name="format">The user-defined format.</param>
    /// <param name="sections">Where the sections are written.</param>
    /// <param name="kind">
    /// What the whole format formats: what the first of its sections that is more than literals does, whichever it is, and literals when
    /// none is (MS-VBA, observed in Excel).
    /// </param>
    public static int Split(ReadOnlySpan<char> format, Span<FormatSection> sections, out FormatSectionKind kind)
    {
        var count = 0;
        var start = 0;
        var index = 0;
        kind = FormatSectionKind.Literal;
        while (index < format.Length)
        {
            if (TryReadLiteral(format, ref index, out _))
            {
                continue;
            }

            if (format[index] == ';')
            {
                Add(format, start, index, sections, ref count, ref kind);
                if (count == Most)
                {
                    return count;
                }

                start = index + 1;
            }

            index++;
        }

        Add(format, start, Math.Min(index, format.Length), sections, ref count, ref kind);
        return count;
    }

    private static void Add(ReadOnlySpan<char> format, int start, int end, Span<FormatSection> sections, ref int count, ref FormatSectionKind kind)
    {
        if (kind is FormatSectionKind.Literal)
        {
            kind = KindOf(format[start..end]);
        }

        sections[count++] = new(start, end - start);
    }

    /// <summary>
    /// The length of the colour of a cell's format at <paramref name="index"/>, brackets included, in any case: one of the eight names, or
    /// <c>Color</c> and a number; 0 for none. Its letters are no date symbols.
    /// </summary>
    public static int ColourLength(ReadOnlySpan<char> section, int index)
    {
        if (section[index] != '[')
        {
            return 0;
        }

        var rest = section[(index + 1)..];
        var close = rest.IndexOf(']');
        if (close < 0)
        {
            return 0;
        }

        var name = rest[..close];
        foreach (var colour in Colours)
        {
            if (name.Equals(colour, StringComparison.OrdinalIgnoreCase))
            {
                return close + 2;
            }
        }

        return name.StartsWith("Color", StringComparison.OrdinalIgnoreCase) && name.Length > 5 && !name[5..].ContainsAnyExceptInRange('0', '9')
            ? close + 2
            : 0;
    }

    private static readonly string[] Colours = ["Black", "Blue", "Cyan", "Green", "Magenta", "Red", "White", "Yellow"];

    /// <summary>
    /// What a section formats. A character placeholder, a case or a fill order makes it a string format; otherwise a date or time
    /// symbol makes it a date format, unless a digit placeholder comes before it: <c>"0 units"</c> is a number format, whose letters are
    /// literals, and <c>"hh 0"</c> a date format (MS-VBA, observed in Excel); otherwise a digit placeholder, a separator, a percentage or
    /// an exponent makes it a number format.
    /// </summary>
    public static FormatSectionKind KindOf(ReadOnlySpan<char> section)
    {
        bool text = false, date = false, number = false, placeholder = false;
        var index = 0;
        while (index < section.Length)
        {
            if (TryReadLiteral(section, ref index, out _))
            {
                continue;
            }

            if (ColourLength(section, index) is > 0 and var colour)
            {
                index += colour;
                continue;
            }

            switch (char.ToLowerInvariant(section[index]))
            {
                case '@' or '&' or '<' or '>' or '!':
                    text = true;
                    break;
                case '0' or '#':
                    number = placeholder = true;
                    break;
                case '%' or '.' or ',':
                    number = true;
                    break;
                case 'e' when IsExponent(section, index):
                    number = true;
                    index++;
                    break;
                case 'c' or 'd' or 'w' or 'm' or 'q' or 'y' or 'h' or 'n' or 's':
                    date |= !placeholder;
                    break;
                case 't' when RunOf(section, index) >= 5:
                    date |= !placeholder;
                    break;
                case 'a' when AmPmLength(section, index) is > 0 and var length:
                    date |= !placeholder;
                    index += length - 1;
                    break;
            }

            index++;
        }

        return text ? FormatSectionKind.Text
            : date ? FormatSectionKind.Date
            : number ? FormatSectionKind.Number
            : FormatSectionKind.Literal;
    }

    /// <summary>Whether an <c>E</c> or an <c>e</c> at <paramref name="index"/> is followed by the sign of an exponent.</summary>
    public static bool IsExponent(ReadOnlySpan<char> section, int index)
        => index + 1 < section.Length && section[index + 1] is '+' or '-';

    /// <summary>How many times the letter at <paramref name="index"/> is repeated from there, in either case.</summary>
    public static int RunOf(ReadOnlySpan<char> section, int index)
    {
        var letter = char.ToLowerInvariant(section[index]);
        var end = index + 1;
        while (end < section.Length && char.ToLowerInvariant(section[end]) == letter)
        {
            end++;
        }

        return end - index;
    }

    /// <summary>The length of the AM/PM symbol at <paramref name="index"/>, in any case: 5 for <c>AM/PM</c>, 4 for <c>AMPM</c>, 3 for <c>A/P</c>; 0 for none.</summary>
    public static int AmPmLength(ReadOnlySpan<char> section, int index)
    {
        var rest = section[index..];
        return rest.StartsWith("am/pm", StringComparison.OrdinalIgnoreCase) ? 5
            : rest.StartsWith("ampm", StringComparison.OrdinalIgnoreCase) ? 4
            : rest.StartsWith("a/p", StringComparison.OrdinalIgnoreCase) ? 3
            : 0;
    }
}
