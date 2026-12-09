using RDCore.SDK.Runtime;

namespace RDCore.Runtime.LanguageCore.StdLib.Abstract;

/// <summary>
/// States what a standard-library member reaches outside the program, which the execution policy decides its calls by (RD-VBAL §2.6.3, error 70). A member
/// without it is <see cref="ExecutionCategory.Workspace"/>: it reaches nothing outside the session, and the policy never refuses it.
/// </summary>
/// <remarks>
/// The symbol of the member carries it as <see cref="StdLibSymbolProperties.Category"/>. <see cref="ExecutionCategory.Registry"/> applies only where the
/// session keeps its settings in the Windows Registry; with the workspace application settings the member writes the workspace's own file.
/// </remarks>
/// <param name="category">What the member reaches.</param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StdLibCategoryAttribute(ExecutionCategory category) : Attribute
{
    /// <summary>
    /// What the member reaches.
    /// </summary>
    public ExecutionCategory Category { get; } = category;
}
