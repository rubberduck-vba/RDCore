using System.Text.RegularExpressions;
using RDCore.Forms.Model;
using RDCore.SDK.Forms;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Symbols;

/// <summary>
/// Whether the form that a port read holds everything its <c>.frx</c> does. The port
/// keeps the file otherwise.
/// </summary>
internal static partial class FormCompanion
{
    /// <summary>
    /// The form and the controls whose data in the <c>.frx</c> a port leaves behind.
    /// </summary>
    /// <param name="userForm">Whether the form is a UserForm, whose <c>.frx</c> is its controls; a VB6 form's is what its properties cite.</param>
    /// <param name="form">The form, as the port read it.</param>
    /// <param name="designer">The <c>.frm</c> file's text, up to the end of its designer block.</param>
    /// <param name="fileName">The <c>.frx</c> file's name.</param>
    /// <param name="companion">The <c>.frx</c> file's bytes.</param>
    /// <returns>Their names, none when the form holds all of it.</returns>
    public static IReadOnlyList<string> LeftBehind(bool userForm, FormDefinition form, string designer, string fileName, byte[] companion)
        => userForm ? LeftOfUserForm(form, designer, companion) : LeftOfVisualBasic6Form(form, designer, fileName);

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

    private static bool IsNamed(string name, string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);

    // Picture = "Form1.frx":0000, or $"Form1.frx":0000 for a long text: a line of a designer block, or the value alone.
    [GeneratedRegex(@"^(?:[^=\r\n]*=)?[ \t]*\$?""(?<file>[^""\r\n]*)""[ \t]*:", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex Citation();

    // the reader keeps the text of each property, bag and control it does not carry over, so a citation left in one of these is data left in the .frx. It
    // reads every citation from the one file it is given, so data of another file is not carried over either.
    private static IReadOnlyList<string> LeftOfVisualBasic6Form(FormDefinition form, string designer, string fileName)
    {
        var owners = form.Components.SelectMany(component => component.UnmodelledProperties.Select(kept => (component.Name, kept.Text))
                .Concat(component.UnmodelledContents.Select(kept => (kept.Name, kept.Text))))
            .Where(kept => Citation().IsMatch(kept.Text)).Select(kept => kept.Name);
        var isAllOfThisFile = Citation().Matches(designer).All(citation => IsNamed(citation.Groups["file"].Value, fileName));
        return [.. (isAllOfThisFile ? owners : owners.Append(form.Name)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // each control a UserForm's .frx holds is in the form, with each picture, font and tab it stores.
    private static IReadOnlyList<string> LeftOfUserForm(FormDefinition form, string designer, byte[] companion)
    {
        try
        {
            var owners = new List<string>();
            AddLeft(MSFormsReader.Read(FormDesigner.StateOf(designer, companion).Span).Form, form.Root, owners);
            return owners;
        }
        catch (Exception exception) when (exception is FormDesignerFormatException or MSFormsFormatException)
        {
            return [form.Name];
        }
    }

    private static void AddLeft(MSFormsControl control, ComponentInstance ported, List<string> owners)
    {
        if (control.Properties.Stored.Any(property => !IsCarried(control.Properties, property.Key, property.Value, ported)))
        {
            owners.Add(ported.Name);
        }

        foreach (var child in control.Children)
        {
            if (ported.Contents.FirstOrDefault(each => IsNamed(each.Name, child.Name)) is { } component)
            {
                AddLeft(child, component, owners);
            }
            else
            {
                owners.AddRange(child.DescendantsAndSelf().Select(left => left.Name));
            }
        }
    }

    // a number, a flag or a text that RDForms has no property for is kept as text, in full; of a picture, a font or a list, such as a ListBox's column
    // widths, that text is only a summary.
    private static bool IsCarried(MSFormsProperties properties, string property, object value, ComponentInstance ported)
    {
        var isText = ported.UnmodelledProperties.Any(kept => IsNamed(kept.Name, property));
        return value switch
        {
            MSFormsPicture or MSFormsFont => !isText,
            IReadOnlyList<MSFormsTab> tabs => !isText && tabs.All(tab => HasKey(tab.Caption, tab.Accelerator)),
            char key => isText || !properties.TryGet<string>("Caption", out var caption) || HasKey(caption, key),
            int or uint or double or bool or string => true,
            _ => false,
        };
    }

    // an access key is ported as a mark in the caption: one the caption does not have is lost.
    private static bool HasKey(string caption, char key) => key == '\0' || caption.Contains(key, StringComparison.OrdinalIgnoreCase);
}
