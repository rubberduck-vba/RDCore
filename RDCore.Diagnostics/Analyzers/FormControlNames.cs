using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Workspace.Forms;
using RDCore.Symbols;

namespace RDCore.Diagnostics.Analyzers;

/// <summary>
/// The names of a form's controls, where the form's designer declares them, which a rule about names applies to.
/// </summary>
/// <remarks>
/// A Visual Basic 6.0 form declares its controls in its module's text; an RDForms form in its document, which is a document of its own
/// (<see cref="FormDesigner.RDFormsDocumentExtension"/>): the names are found there, and none in the form's module. A UserForm keeps them in its <c>.frx</c>,
/// where no diagnostic can be shown: it has none here. The controls of a control array are one name, reported at the first of them. The form's own name is
/// the module's.
/// </remarks>
internal static class FormControlNames
{
    /// <summary>
    /// The names of the controls that the document of <paramref name="context"/> declares and <paramref name="isReported"/> picks. A name is looked for in the
    /// text only once it is picked.
    /// </summary>
    /// <param name="context">The module, or the form's document.</param>
    /// <param name="isReported">Whether a name breaks the rule.</param>
    public static IEnumerable<DeclaredName> In(ModuleAnalysisContext context, Func<string, bool> isReported)
    {
        if (context.ParseResult.Designer is not { } form || (form.Kind is FormDesignerKind.RDForms && !IsFormDocument(context.Document)))
        {
            yield break;
        }

        foreach (var name in form.DeclaredControls().Select(control => control.Name).Where(name => name.Length > 0 && isReported(name)))
        {
            if (ControlNamePlaces.Of(form, name) is { } range)
            {
                yield return new(name, range, IsControl: true);
            }
        }
    }

    private static bool IsFormDocument(Uri document)
        => Path.GetExtension(document.IsAbsoluteUri ? document.LocalPath : document.OriginalString)
            .Equals(FormDesigner.RDFormsDocumentExtension, StringComparison.OrdinalIgnoreCase);
}
