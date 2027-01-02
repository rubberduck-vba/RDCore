using RDCore.SDK.Workspace;
using RDCore.SDK.Workspace.Forms;
using System.Text.RegularExpressions;

namespace RDCore.Symbols;

/// <summary>
/// Another project of the workspace than the one a form is ported in. A module that two projects list has one text, which has to be right in both
/// (RD-VBAL §2.2.3).
/// </summary>
/// <param name="Name">The project's name.</param>
/// <param name="Unit">The unit of <c>VB.Screen</c> in the project once the form is ported: the port changes it only where the project lists the form.</param>
/// <param name="Modules">The files of its modules.</param>
/// <param name="TextOf">The text of one of them.</param>
public sealed partial record FormPortProject(string Name, FormPortUnit Unit, IReadOnlyList<Uri> Modules, Func<Uri, string> TextOf)
{
    /// <summary>
    /// A project as it is before the port.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="language">The language of a project whose file says none.</param>
    /// <param name="modules">The files of its modules.</param>
    /// <param name="form">The form's <c>.frm</c> file, which the project may list.</param>
    /// <param name="textOf">The text of a file of it.</param>
    public static FormPortProject Of(RDCoreProject project, SupportedLanguage language, IReadOnlyList<Uri> modules, Uri form, Func<Uri, string> textOf)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(modules);
        return new(project.Name, modules.Any(module => IsOneFile(module, form)) ? FormPortUnit.Of(project, language)
            : new(project.ScreenUnitIn(SupportedLanguages.OfProject(project) ?? language)), modules, textOf);
    }

    internal static bool IsOneFile(Uri one, Uri other) => WorkspacePaths.Same(one.LocalPath, other.LocalPath);

    internal static bool IsAnFrm(Uri module) => string.Equals(Path.GetExtension(module.LocalPath), ".frm", StringComparison.OrdinalIgnoreCase);

    internal bool Lists(Uri module) => Modules.Any(listed => IsOneFile(listed, module));

    // whether some of its forms are in another unit than its Screen once the form is ported: a VB6 form that is not ported, in pixels, or one that is, in twips.
    // A UserForm is none of them: it is in points, and no variable of VB's classes holds it.
    internal bool IsMixedAfter(Uri form)
        => Unit.Unit == ProjectScreenUnit.Pixels
            ? Modules.Any(module => IsAnFrm(module) && !IsOneFile(module, form) && FormDesigner.KindOf(TextOf(module)) != FormDesignerKind.MSForms)
            : Lists(form) || Modules.Any(module => ProjectModuleKinds.IsRDFormsModule(module.LocalPath));

    // the files of its own modules that name Screen: the port of a form in another project does not write them again.
    internal IReadOnlyList<string> FilesWithScreen(IReadOnlyList<Uri> shared)
        => [.. Modules.Where(module => !shared.Any(other => IsOneFile(module, other)) && ScreenName().IsMatch(TextOf(module)))
            .Select(module => Path.GetFileName(module.LocalPath))];

    [GeneratedRegex(@"\bScreen\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScreenName();
}
