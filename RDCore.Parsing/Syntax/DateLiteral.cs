using RDCore.SDK.Model.Values.Intrinsic;
using System.Globalization;

namespace RDCore.Parsing.Syntax;

/// <summary>
/// Reads the value of a date literal token (<strong>MS-VBAL §3.3.3</strong>). Shared by the declaration pass and the conditional-compilation pass, so that a
/// literal is the same date in both, or a date in neither.
/// </summary>
internal static class DateLiteral
{
    // the first year of a Date.
    private const int FirstYear = 100;

    /// <summary>
    /// The value of a date literal, its <c>#</c> delimiters included, or <see langword="null"/> when the text cannot be read as a date: the caller reports it.
    /// </summary>
    /// <remarks>
    /// A literal has English month names, and the same value whatever the culture of the machine is. One with no date is a time of 1899/12/30.
    /// </remarks>
    public static VBDateValue? Read(string token)
    {
        var text = token.Trim('#');
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var value))
        {
            return null;
        }

        // a time with no date is read on the first day of the year 1, and so is a literal that writes that day: read on the current date, only the time moves.
        var isTimeOnly = value.Date == DateTime.MinValue
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var today) && today.Year >= FirstYear;

        return isTimeOnly || value.Year >= FirstYear ? new VBDateValue(value.ToOADate()) : null;
    }
}
