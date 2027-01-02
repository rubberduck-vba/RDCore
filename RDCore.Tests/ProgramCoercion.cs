using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Runtime;

namespace RDCore.Tests;

/// <summary>
/// The let-coercion an external host gives RDForms: the engine's own, as the product composes it.
/// </summary>
internal static class ProgramCoercion
{
    public static ILetCoercion Of(RegionalSettings regional) => new AutomationLetCoercion(regional);
}
