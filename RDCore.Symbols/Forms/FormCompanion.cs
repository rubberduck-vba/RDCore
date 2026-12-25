using System.Globalization;
using System.Text.RegularExpressions;
using RDCore.Forms.Model;
using RDCore.SDK.Forms;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;

namespace RDCore.Symbols;

/// <summary>
/// Whether the form that a port read holds everything its <c>.frx</c> does. What is looked for is what was carried over: anything else counts as left behind,
/// and the port keeps the file.
/// </summary>
internal static partial class FormCompanion
{
    /// <summary>
    /// The form and the controls whose data in the <c>.frx</c> a port leaves behind.
    /// </summary>
    /// <param name="userForm">Whether the form is a UserForm, whose <c>.frx</c> is its controls; a VB6 form's is what its properties cite.</param>
    /// <param name="form">The form, as the port read it.</param>
    /// <param name="findings">What the read reports: for a VB6 form, each at its line of the designer block.</param>
    /// <param name="designer">The <c>.frm</c> file's text, up to the end of its designer block.</param>
    /// <param name="fileName">The <c>.frx</c> file's name.</param>
    /// <param name="companion">The <c>.frx</c> file's bytes.</param>
    /// <returns>Their names, none when the form holds all of it.</returns>
    public static IReadOnlyList<string> LeftBehind(bool userForm, FormDefinition form, IReadOnlyList<RefactorNotice> findings, string designer, string fileName,
        byte[] companion)
    {
        var reported = findings.Select(finding => finding.Location?.Range.Start.Line).ToHashSet();
        return userForm ? LeftOfUserForm(form, designer, companion)
            : [.. BlocksOf(designer).Where(block => block.Citations.Any(citation => !IsCarried(block, citation))).Select(block => block.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)];

        // the reader keeps what it does not carry over among what the form's class does not model, reports it at its line, or takes a later line in its place.
        // It reads each citation from the one file it is given, so one of another file is not carried over.
        bool IsCarried(Block block, (string Property, string File, int Line) citation)
            => string.Equals(citation.File, fileName, StringComparison.OrdinalIgnoreCase)
                && !reported.Contains(citation.Line)
                && block.Written.Count(property => IsNamed(property, citation.Property)) == 1
                && form.Components.Where(each => IsNamed(each.Name, block.Name) && each.Index == block.Index).ToList() is [var component]
                && !component.UnmodelledProperties.Any(kept => IsNamed(kept.Name, citation.Property));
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

    private static bool IsNamed(string name, string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);

    // a component's block: its properties and its bags (a Font, an ImageList's Images), each as often as it is written, and those that cite a file, with the
    // line, counted from 0. What a bag holds is the bag's.
    private sealed record Block(string Name, List<string> Written, List<(string Property, string File, int Line)> Citations)
    {
        public int? Index { get; set; }
    }

    private static List<Block> BlocksOf(string designer)
    {
        var (blocks, open, bags) = (new List<Block>(), new Stack<Block>(), new Stack<string>());
        foreach (var (at, text) in designer.Split(["\r\n", "\r", "\n"], StringSplitOptions.None).Index())
        {
            var line = text.Trim();
            string[] words = [.. line.Split([' ', '\t'], 4, StringSplitOptions.RemoveEmptyEntries), string.Empty, string.Empty, string.Empty];
            switch (words[0].ToUpperInvariant())
            {
                case "BEGIN" when bags.Count == 0:
                    open.Push(new Block(words[2], [], []));
                    blocks.Add(open.Peek());
                    break;
                case "END" when line.Length == 3:
                    bags.Clear();
                    open.TryPop(out _);
                    break;
                case "ENDPROPERTY":
                    bags.TryPop(out _);
                    break;
                case var keyword when open.TryPeek(out var block):
                    var name = keyword == "BEGINPROPERTY" ? words[1] : line.Split('=')[0].Trim();
                    if (Citation().Match(line) is { Success: true } citation)
                    {
                        block.Citations.Add((bags.LastOrDefault(name), citation.Groups["file"].Value, at));
                    }

                    if (bags.Count == 0)
                    {
                        block.Written.Add(name);
                        block.Index = IsNamed(name, "Index") && int.TryParse(line.Split('=', '\'').ElementAtOrDefault(1), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var index) ? index : block.Index;
                    }

                    if (keyword == "BEGINPROPERTY")
                    {
                        bags.Push(name);
                    }

                    break;
            }
        }

        return blocks;
    }

    // Picture = "Form1.frx":0000, or $"Form1.frx":0000 for a long text.
    [GeneratedRegex(@"^[^=]+=\s*\$?""(?<file>[^""]*)""\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex Citation();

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
