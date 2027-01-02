using RDCore.SDK.Workspace;

namespace RDCore.Symbols;

/// <summary>
/// The unit of <c>VB.Screen</c> in the project a form is ported in, once it has the RDForms form: what the code of the port is written for.
/// </summary>
/// <param name="Unit">The unit.</param>
/// <param name="IsNew">
/// Whether the port is what changes the unit, as the first form of a Visual Basic 6.0 project whose project file says pixels does
/// (<see cref="RDCoreProject.ScreenUnitIn"/>): the other modules of the project read <c>Screen</c> in twips until then.
/// </param>
public sealed record FormPortUnit(ProjectScreenUnit Unit, bool IsNew = false)
{
    /// <summary>
    /// The unit of a project once one of its forms is ported.
    /// </summary>
    /// <param name="project">The project, as it is before the port.</param>
    /// <param name="environmentLanguage">The language of the environment, which is the project's where its project file says none.</param>
    public static FormPortUnit Of(RDCoreProject project, SupportedLanguage environmentLanguage)
    {
        ArgumentNullException.ThrowIfNull(project);
        var language = SupportedLanguages.OfProject(project) ?? environmentLanguage;
        var form = new RDCoreModule { RelativeUri = "Form" + ProjectModuleKinds.RDFormsModuleExtension };
        var ported = (project with { Modules = [.. project.Modules, form] }).ScreenUnitIn(language);
        return new(ported, IsNew: ported != project.ScreenUnitIn(language));
    }

    /// <summary>
    /// The project with the unit its user asks for, where the project has the choice: a Visual Basic 6.0 project, until it has an RDForms form.
    /// </summary>
    /// <param name="project">The project, as it is before the port.</param>
    /// <param name="environmentLanguage">The language of the environment, which is the project's where its project file says none.</param>
    /// <param name="asked">The unit asked for; <see langword="null"/> for the project's own.</param>
    /// <returns>The project; <see langword="null"/> when its unit is another, and the code of the project is written for it.</returns>
    public static RDCoreProject? Choose(RDCoreProject project, SupportedLanguage environmentLanguage, ProjectScreenUnit? asked)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (asked is not { } unit)
        {
            return project;
        }

        var chosen = project.Modules.Any(module => ProjectModuleKinds.IsRDFormsModule(module.RelativeUri)) ? project
            : project with { ScreenUnit = unit == ProjectScreenUnit.Pixels ? unit : null };
        return Of(chosen, environmentLanguage).Unit == unit ? chosen : null;
    }
}
