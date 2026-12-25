using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using RDCore.Forms.Import.VB6;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Forms;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Symbols;

/// <summary>
/// Whether the <c>.xaml</c> that a port writes holds everything the form's <c>.frx</c> does. What is looked for is what was carried over: data that nothing
/// here recognizes counts as left behind, and a port keeps the file.
/// </summary>
internal static partial class FormCompanion
{
    // what the VBE writes before a UserForm's compound file.
    private const int BlobHeaderSize = 24;

    /// <summary>
    /// What a <c>.frx</c> holds that the <c>.xaml</c> does not.
    /// </summary>
    /// <param name="userForm">Whether the form is a UserForm, whose <c>.frx</c> is its controls; a VB6 form's is a record for each property that cites it.</param>
    /// <param name="name">The form's name.</param>
    /// <param name="designer">The <c>.frm</c> file's text, up to the end of its designer block.</param>
    /// <param name="fileName">The <c>.frx</c> file's name.</param>
    /// <param name="companion">The <c>.frx</c> file's bytes.</param>
    /// <param name="xaml">The <c>.xaml</c> document's text, as the port writes it.</param>
    /// <returns>
    /// The names of the form and the controls whose data is left behind; and whether the file has data that belongs to none of them, once that list is empty.
    /// </returns>
    public static (IReadOnlyList<string> Owners, bool HasMore) LeftBehind(bool userForm, string name, string designer, string fileName, byte[] companion,
        string xaml)
    {
        if (FormXaml.Read(xaml).Form is not { } written)
        {
            return ([name], false);
        }

        return userForm ? LeftOfUserForm(designer, companion, written, name) : LeftOfRecords(designer, fileName, companion, written, name);
    }

    /// <summary>
    /// Whether a module cites a <c>.frx</c>, which a <c>.frm</c> that was copied by hand can share with the one it is a copy of.
    /// </summary>
    /// <param name="module">The module.</param>
    /// <param name="frx">The <c>.frx</c> file's path.</param>
    /// <returns><see langword="true"/> when the module's designer block cites the file, from the file's own folder.</returns>
    public static bool IsCitedBy(ParsedModule module, string frx)
        => module is { Parse.Designer: { } designer, Document: { } document }
            && WorkspacePaths.Same(Path.GetDirectoryName(document.LocalPath) ?? string.Empty, Path.GetDirectoryName(frx) ?? string.Empty)
            && (designer.DesignerText ?? designer.Properties.GetValueOrDefault("OleObjectBlob") ?? string.Empty)
                .Contains($"\"{Path.GetFileName(frx)}\":", StringComparison.OrdinalIgnoreCase);

    // a UserForm's: each control is in the .xaml, with each picture, font and tab it stores.
    private static (IReadOnlyList<string> Owners, bool HasMore) LeftOfUserForm(string designer, byte[] companion, FormDefinition written, string name)
    {
        try
        {
            var state = FormDesigner.StateOf(designer, companion);
            var owners = new List<string>();
            AddLeft(MSFormsReader.Read(state.Span).Form, written.Root, owners);
            return (owners, BlobHeaderSize + state.Length != companion.Length);
        }
        catch (Exception exception) when (exception is FormDesignerFormatException or MSFormsFormatException)
        {
            return ([name], false);
        }
    }

    private static void AddLeft(MSFormsControl control, ComponentInstance written, List<string> owners)
    {
        if (control.Properties.Stored.Any(property => !IsCarried(control.Properties, property.Key, property.Value, written)))
        {
            owners.Add(written.Name);
        }

        foreach (var child in control.Children)
        {
            if (written.Contents.FirstOrDefault(each => string.Equals(each.Name, child.Name, StringComparison.OrdinalIgnoreCase)) is { } component)
            {
                AddLeft(child, component, owners);
            }
            else
            {
                owners.AddRange(child.DescendantsAndSelf().Select(left => left.Name));
            }
        }
    }

    // a number or a text that RDForms has no property for is in the .xaml as text; of a picture, a font or a list, that text is only a summary.
    private static bool IsCarried(MSFormsProperties properties, string property, object value, ComponentInstance written)
    {
        var isText = written.UnmodelledProperties.Any(kept => string.Equals(kept.Name, property, StringComparison.OrdinalIgnoreCase));
        return value switch
        {
            MSFormsPicture picture => written.SetValues.Values.OfType<byte[]>().Any(bytes => picture.Data.Span.SequenceEqual(bytes)),
            MSFormsFont => !isText,
            IReadOnlyList<MSFormsTab> tabs => !isText && tabs.All(tab => HasKey(tab.Caption, tab.Accelerator)),
            char key => isText || !properties.TryGet<string>("Caption", out var caption) || HasKey(caption, key),
            _ => true,
        };
    }

    // an access key is ported as a mark in the caption: one the caption does not have is lost.
    private static bool HasKey(string caption, char key) => key == '\0' || caption.Contains(key, StringComparison.OrdinalIgnoreCase);

    // a VB6 form's: each record a property cites is a value of that component in the .xaml, and these records are the whole file.
    private static (IReadOnlyList<string> Owners, bool HasMore) LeftOfRecords(string designer, string fileName, byte[] companion, FormDefinition written,
        string name)
    {
        var values = written.Components.ToLookup(component => component.Name, ValuesOf, StringComparer.OrdinalIgnoreCase);
        var owners = new List<string>();
        var records = new List<(int Start, int End)>();
        foreach (var (component, file, offset, isLong) in CitationsOf(designer, name))
        {
            var length = string.Equals(file, fileName, StringComparison.OrdinalIgnoreCase) && offset >= 0 && offset < companion.Length
                ? values[component].SelectMany(each => each).Select(value => LengthOf(companion.AsSpan(offset), value, isLong))
                    .Append(LengthOfNothing(companion.AsSpan(offset), isLong)).Max()
                : null;
            if (length is { } read)
            {
                records.Add((offset, offset + read));
            }
            else
            {
                owners.Add(component);
            }
        }

        var end = 0;
        foreach (var record in records.OrderBy(record => record.Start).TakeWhile(record => record.Start <= end))
        {
            end = Math.Max(end, record.End);
        }

        return ([.. owners.Distinct(StringComparer.OrdinalIgnoreCase)], end < companion.Length);
    }

    // each property of the designer block that cites a file, with the component whose block it is in; IsLong for $"Form1.frx":0000, a text with a 4-byte length.
    private static IEnumerable<(string Component, string File, int Offset, bool IsLong)> CitationsOf(string designer, string name)
    {
        var blocks = new Stack<string>();
        foreach (var line in designer.Split('\r', '\n').Select(line => line.Trim()))
        {
            if (BeginLine().Match(line) is { Success: true } begin)
            {
                blocks.Push(begin.Groups["name"].Value);
            }
            else if (line.Equals("End", StringComparison.OrdinalIgnoreCase))
            {
                blocks.TryPop(out _);
            }
            else if (Citation().Match(line) is { Success: true } citation)
            {
                var offset = int.TryParse(citation.Groups["offset"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var at) ? at : -1;
                yield return (blocks.TryPeek(out var component) ? component : name, citation.Groups["file"].Value.Replace("\"\"", "\"", StringComparison.Ordinal),
                    offset, citation.Groups["long"].Success);
            }
        }
    }

    private static IEnumerable<object> ValuesOf(ComponentInstance component)
        => component.SetValues.Values.OfType<object>().SelectMany(value => value is IReadOnlyList<ListImage> images
            ? images.SelectMany(image => new object[] { image.Picture, image.Key, image.Tag })
            : [value]);

    // the length of the record, where it is the value's; null where it is not.
    private static int? LengthOf(ReadOnlySpan<byte> record, object value, bool isLong)
    {
        switch (value)
        {
            case string text:
                return TextOf(record, isLong) is { } read && read.Text == text ? read.Length : null;
            case byte[] picture when !isLong:
                return LengthOfPicture(record, picture);
            case IReadOnlyList<string> items when !isLong:
                return ItemsOf(record) is { } list && list.Items.SequenceEqual(items) ? list.Length : null;
            case IReadOnlyList<int> numbers when !isLong:
                return ItemsOf(record) is { } data && data.Items.Select(NumberOf).SequenceEqual(numbers.Select(number => (int?)number)) ? data.Length : null;
            default:
                return null;
        }
    }

    // a text or a picture of no bytes: there is nothing to carry over.
    private static int? LengthOfNothing(ReadOnlySpan<byte> record, bool isLong)
        => isLong ? (TextOf(record, isLong) is ({ Length: 0 }, var length) ? length : null) : LengthOfPicture(record, []);

    // a 4-byte length and the text; or a 1-byte length and the text, which ends at its first NUL.
    private static (string Text, int Length)? TextOf(ReadOnlySpan<byte> record, bool isLong)
    {
        var start = isLong ? 4 : 1;
        if (record.Length < start)
        {
            return null;
        }

        var length = isLong ? BinaryPrimitives.ReadInt32LittleEndian(record) : record[0];
        if (length < 0 || length > record.Length - start)
        {
            return null;
        }

        var text = VB6ImportOptions.Default.Encoding.GetString(record.Slice(start, length));
        return (isLong ? text : text.Split('\0')[0], start + length);
    }

    // a 4-byte length of the rest, the class of the picture where an ActiveX control saved it, a signature, the 4-byte length of the image, and the image.
    private static int? LengthOfPicture(ReadOnlySpan<byte> record, ReadOnlySpan<byte> picture)
    {
        foreach (var start in (ReadOnlySpan<int>)[12, 28])
        {
            if (record.Length >= start && BinaryPrimitives.ReadInt32LittleEndian(record) == start - 4 + picture.Length
                && BinaryPrimitives.ReadInt32LittleEndian(record[(start - 4)..]) == picture.Length && record[start..].StartsWith(picture))
            {
                return start + picture.Length;
            }
        }

        return null;
    }

    // a 2-byte count, 2 bytes that mean nothing where it is not 0, then the 2-byte length and the text of each item.
    private static (IReadOnlyList<string> Items, int Length)? ItemsOf(ReadOnlySpan<byte> record)
    {
        if (record.Length < 2)
        {
            return null;
        }

        var items = new string[BinaryPrimitives.ReadUInt16LittleEndian(record)];
        var at = items.Length == 0 ? 2 : 4;
        for (var index = 0; index < items.Length; index++)
        {
            if (record.Length < at + 2)
            {
                return null;
            }

            var length = BinaryPrimitives.ReadUInt16LittleEndian(record[at..]);
            if (record.Length < at + 2 + length)
            {
                return null;
            }

            items[index] = VB6ImportOptions.Default.Encoding.GetString(record.Slice(at + 2, length));
            at += 2 + length;
        }

        return (items, at);
    }

    // an item's data is the text of its number, which ends at its first NUL.
    private static int? NumberOf(string item)
        => int.TryParse(item.Split('\0')[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;

    [GeneratedRegex(@"^Begin\b(\s+\S+)?(\s+(?<name>\S+))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BeginLine();

    [GeneratedRegex(@"^[^=]+=\s*(?<long>\$)?""(?<file>([^""]|"""")*)""\s*:\s*(?<offset>[0-9A-Fa-f]+)", RegexOptions.CultureInvariant)]
    private static partial Regex Citation();
}
