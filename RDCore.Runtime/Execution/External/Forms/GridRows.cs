using RDCore.Runtime.Semantics.Conversion;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Complex;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace RDCore.Runtime.Execution.External.Forms;

/// <summary>
/// The rows a program assigns to a DataGrid's <c>ItemsSource</c>: the array each grid keeps, and the texts its window shows.
/// </summary>
internal static class GridRows
{
    // the array assigned to each grid, by the server's handle of the control: it goes with the handle, and nothing has to release it.
    private static readonly ConditionalWeakTable<object, VBArrayValue> Assigned = [];

    /// <summary>
    /// The array last assigned to the grid <paramref name="grid"/>, or <see langword="null"/>.
    /// </summary>
    /// <param name="grid">The server's handle of the grid.</param>
    public static VBArrayValue? Of(object grid) => Assigned.TryGetValue(grid, out var rows) ? rows : null;

    /// <summary>
    /// Keeps <paramref name="rows"/> as the array assigned to <paramref name="grid"/>; <see langword="null"/> forgets it.
    /// </summary>
    /// <param name="grid">The server's handle of the grid.</param>
    /// <param name="rows">The array, which is kept as it is, without a copy.</param>
    public static void Keep(object grid, VBArrayValue? rows)
    {
        if (rows is null)
        {
            _ = Assigned.Remove(grid);
            return;
        }

        Assigned.AddOrUpdate(grid, rows);
    }

    /// <summary>
    /// The texts of <paramref name="source"/>, rows by columns from 0, as a <c>String</c> takes each of its cells (<strong>MS-VBAL §5.5.1.2.4</strong>),
    /// <c>Null</c> and <c>Empty</c> as "". <see langword="false"/> for an array that does not have two dimensions, or that has a cell with no text: an object,
    /// an array, a record or an error.
    /// </summary>
    /// <param name="source">The array.</param>
    /// <param name="culture">The culture a date is written in.</param>
    /// <param name="regional">The regional settings a number is written in.</param>
    /// <param name="texts">The texts.</param>
    public static bool TryTextsOf(VBArrayValue source, CultureInfo? culture, RegionalSettings? regional, [NotNullWhen(true)] out string[,]? texts)
    {
        texts = null;

        // an element of an object or a record type has no value to read from its cell alone, and none has a text.
        if (source.Rank != 2 || source.ItemType is VBClassType or VBObjectType or VBUnknownType or VBUserDefinedType)
        {
            return false;
        }

        var (rows, columns) = (source.Dimensions[0], source.Dimensions[1]);
        var cells = new string[rows.Length, columns.Length];
        for (var row = 0; row < rows.Length; row++)
        {
            for (var column = 0; column < columns.Length; column++)
            {
                if (TextOf(source[rows.LowerBound + row, columns.LowerBound + column], culture, regional) is not { } text)
                {
                    return false;
                }

                cells[row, column] = text;
            }
        }

        texts = cells;
        return true;
    }

    private static string? TextOf(VBTypedValue? cell, CultureInfo? culture, RegionalSettings? regional) => cell switch
    {
        VBVariantValue variant => TextOf(variant.TypedValue, culture, regional),
        VBNullValue => string.Empty,
        // a Byte() is let-coerced to a String, but an array in a cell is not a text of the grid's.
        null or VBArrayValue => null,
        _ => ValueConversions.ToText(cell, culture, regional) is { IsSuccess: true, Value: VBStringValue text } ? text.Value ?? string.Empty : null,
    };
}
