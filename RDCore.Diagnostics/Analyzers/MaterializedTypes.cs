using RDCore.Diagnostics.Model;
using RDCore.SDK.Extensibility.Diagnostics;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Platform.Protocol;
using RDCore.SDK.Semantics.Flow;

namespace RDCore.Diagnostics.Analyzers;

// RD-VBAL §2.4.4: the type a declaration of a Variant local can state without changing what the program does. Its writes give its subtypes, and any other
// candidates (what its uses expect) are added to them; they resolve to one type when the subtype of every write is known. No read may find the initial value,
// which a Variant holds as Empty and no other type does.
internal static class MaterializedTypes
{
    public static string? Of(ModuleAnalysisContext context, DeclarationFactDto local, IEnumerable<string>? candidates = null)
    {
        if (context.Semantics is not { } semantics || local.AssignedSubtypes is not { IsComplete: true } assigned)
        {
            return null;
        }

        var reads = semantics.Procedures.SelectMany(procedure => procedure.VariantReads ?? []).Where(read => read.Variable == local.Symbol);
        if (reads.Any(read => !read.Subtypes.IsComplete || read.Subtypes.Subtypes.Contains(VBTypeNames.VBEmpty, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        return Declarable(context, VariantSubtypes.Of(assigned.Subtypes.Concat(candidates ?? []), isComplete: true, semantics.Is64Bit).Resolve());
    }

    // a code action spawns no new diagnostic: an As Integer is RDC00201's, when it is enabled, and Long would change the arithmetic the code does.
    public static string? Declarable(ModuleAnalysisContext context, string? type)
        => string.Equals(type, VBTypeNames.VBInteger, StringComparison.OrdinalIgnoreCase)
            && context.IsEnabled(RDCoreDiagnosticId.IntegerDataTypeDeclaration.ToCode())
                ? null
                : type;
}
