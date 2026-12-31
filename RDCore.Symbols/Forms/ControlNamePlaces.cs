using RDCore.Forms.Xaml;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Symbols;

/// <summary>
/// Where the text of a form declares a control: the place of its name.
/// </summary>
/// <remarks>
/// RDCore.Diagnostics compiles this file too: it uses the form model without the rest of this assembly.
/// </remarks>
internal static class ControlNamePlaces
{
    /// <summary>
    /// The place of the name of a control in the text that declares it (<see cref="FormDescriptor.DesignerText"/>): the document (<c>.xaml</c>) of an RDForms
    /// form, or the module (<c>.frm</c>) of a Visual Basic 6.0 one.
    /// </summary>
    /// <param name="form">The form.</param>
    /// <param name="name">The name of the control, in any case.</param>
    /// <returns>
    /// The first place, for a control array; <see langword="null"/> for a name the form gives no control, and for a UserForm, whose controls are in its
    /// <c>.frx</c>.
    /// </returns>
    public static SourceRange? Of(FormDescriptor form, string name)
        => form.DesignerText is not { } text ? null
            : form.Kind switch
            {
                FormDesignerKind.VisualBasic6 => FormDesigner.ControlNameRangesOf(text, name) is [var first, ..] ? first : null,
                FormDesignerKind.RDForms => InDocument(form, text, name),
                _ => null,
            };

    // the places that write the name are in the document's order, but for the form's own, which comes first: a menu's name is written by the ContextMenu of
    // each control that shows it too, which may come before the menu.
    private static SourceRange? InDocument(FormDescriptor form, string text, string name)
    {
        var ranges = FormXaml.NameRangesOf(text, name).Skip(string.Equals(form.Name, name, StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        foreach (var range in ranges.Where(range => IsNameAttribute(text, range.Offset)))
        {
            // from 1 there, and from 0 here.
            return new SourceRange(new SourcePosition(range.Line - 1, range.Column - 1), new SourcePosition(range.Line - 1, range.Column - 1 + range.Length));
        }

        return null;
    }

    // whether the attribute whose value starts at the offset, after its quote, is Name.
    private static bool IsNameAttribute(string text, int offset)
        => text.AsSpan(0, offset - 1).TrimEnd() is [.. var attribute, '='] && attribute.TrimEnd().EndsWith("Name", StringComparison.Ordinal);
}
