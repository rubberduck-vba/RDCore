using RDCore.Runtime.Execution;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Source;
using RDCore.SDK.Model.Symbols;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Symbols.VBProject;
using RDCore.SDK.Model.Types;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// How many copies of an array a late-bound call given it in parentheses makes: the one the parentheses are (<strong>MS-VBAL §5.6.6</strong>), and no other
/// beyond what the call makes of the same array written without them.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.6.6 Parenthesized Expressions")]
public sealed class ParenthesizedArrayCopyTests
{
    // the array is the one element of another, V: a copy of V copies its bytes, with nothing made for each Long, so what is allocated counts the copies. One
    // of its elements is written: an array has no bytes to copy before that.
    private const int Elements = 100_000;
    private const int CopyBytes = Elements * sizeof(int);
    private const int Calls = 20;

    private static VBModuleFieldVariableMemberSymbol Variant(string name)
        => new(TestUri.WorkspaceRoot(), RuntimeSourceHarness.ModuleUri, name, ScopeKind.Module, VBVariantType.TypeInfo,
            SourceRange.Empty, SourceRange.Empty, AccessModifier.Implicit);

    private static double CopiesPerCall(string call)
    {
        var marks = new MidStatementTests.AllocationMarks();
        var (_, outcome) = RuntimeSourceHarness.Run(null, [Variant("C"), Variant("V")], marks, standardLibrary: true,
            "Dim b() As Long", "Dim i As Long", $"ReDim b(1 To {Elements})", "b(1) = 1", "V = Array(b)", "Set C = New Collection",
            "Debug.Print", $"For i = 1 To {Calls}", call, "Next", "Debug.Print");

        Assert.AreEqual(RuntimeExecutionOutcomeKind.ExitProcedure, outcome.Kind, outcome.ErrorInfo?.Verbose);
        Assert.HasCount(2, marks.Allocated, "a mark before the loop and one after it");
        return (marks.Allocated[1] - marks.Allocated[0]) / (double)Calls / CopyBytes;
    }

    [TestMethod]
    public void AVariantInParentheses_HoldingAnArray_IsCopiedOnce()
    {
        var without = CopiesPerCall("C.Add V");
        var parenthesized = CopiesPerCall("C.Add (V)");

        Assert.IsGreaterThan(0.5, without, "the collection keeps a copy of its own");
        Assert.AreEqual(1d, parenthesized - without, 0.5, $"{parenthesized:N2} copies a call in parentheses, {without:N2} without");
    }
}
