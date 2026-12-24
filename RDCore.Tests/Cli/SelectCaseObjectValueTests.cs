using RDCore.SDK.Runtime.Abstract.Execution;
using static RDCore.Tests.Cli.ModuleWorkspace;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Select Case</c> compares an object as the value of its default member: in the declared type of the member when the selector is declared as its class,
/// and as a <c>Variant</c> when the selector is one, or is reached late. The object of a <c>Case</c> is compared the same way.
/// </summary>
/// <remarks>
/// Every answer is MS-VBA's, observed in Excel 16.0.20625, for a class of the project.
/// </remarks>
[TestClass]
[TestCategory("MS-VBAL 5.4.2.10 Select Case Statement")]
public sealed class SelectCaseObjectValueTests
{
    private static (string Name, string Source) Box(string type) => ($"{type}Box", ClassModule($"{type}Box", $"Public Held As {type}",
        $"Public Property Get V() As {type}", "Attribute V.VB_UserMemId = 0", "    V = Held", "End Property"));

    private static readonly (string Name, string Source)[] Classes = [Box("String"), Box("Integer"), Box("Variant")];

    private const string Variables = "Dim h As New StringBox, hi As New IntegerBox, hv As New VariantBox, o As Object, oi As Object, v As Variant|"
        + "Dim vn As Variant, vt As Variant, sv As Variant, tx As String, total As String, i As Integer|Set o = h: Set v = h: Set oi = hi";

    // each comparison is a selector, a Case, and whether it matches; all of them run in one program.
    private static async Task AssertCases(string setup, (string Selector, string Case, bool IsMatch)[] comparisons, VBExecutionEngine engine)
    {
        var lines = await RunAsync(Classes, StandardModule("Program",
        [
            "Public Sub Main()", .. Variables.Split('|'), setup,
            .. comparisons.SelectMany(row => new[]
            {
                $"Select Case {row.Selector}", $"Case {row.Case}: Debug.Print \"{row.Selector}, Case {row.Case}: True\"",
                $"Case Else: Debug.Print \"{row.Selector}, Case {row.Case}: False\"", "End Select",
            }),
            "End Sub",
        ]), engine);

        CollectionAssert.AreEqual(comparisons.Select(row => $"{row.Selector}, Case {row.Case}: {row.IsMatch}").ToArray(), lines, string.Join("; ", lines));
    }

    // as text, "20" is from "1" to "9" and is not greater than "4"; the number 20 is the other way around. "Total" is greater than any number.
    [TestMethod]
    [DataRow("5", true, true, true, true, true, VBExecutionEngine.Interpreter)]
    [DataRow("5", true, true, true, true, true, VBExecutionEngine.Compiled)]
    [DataRow("Total", false, true, false, true, false, VBExecutionEngine.Interpreter)]
    [DataRow("Total", false, true, false, true, false, VBExecutionEngine.Compiled)]
    [DataRow("20", true, false, false, true, false, VBExecutionEngine.Interpreter)]
    [DataRow("20", true, false, false, true, false, VBExecutionEngine.Compiled)]
    public Task ATextSelector_IsComparedAsText_AndAVariantOneAsWhatItHolds(
        string text, bool isFrom1To9AsText, bool isOver4AsText, bool isFrom1To9, bool isOver4, bool isFive, VBExecutionEngine engine)
        => AssertCases($"h.Held = \"{text}\": tx = \"{text}\": sv = tx",
            [
                .. from selector in new[] { "h", "tx" }
                   from row in new[] { ("1 To 9", isFrom1To9AsText), ("Is > 4", isOver4AsText), ("5", isFive) }
                   select (selector, row.Item1, row.Item2),
                .. from selector in new[] { "o", "v", "sv" }
                   from row in new[] { ("1 To 9", isFrom1To9), ("Is > 4", isOver4), ("5", isFive) }
                   select (selector, row.Item1, row.Item2),
            ], engine);

    // a number is not equal to a text when both are a Variant's, and is less than it; a declared one is compared with the other as its type says.
    [TestMethod]
    [DataRow(VBExecutionEngine.Interpreter)]
    [DataRow(VBExecutionEngine.Compiled)]
    public Task AnObjectCase_IsAVariantsWhenTheSelectorIs(VBExecutionEngine engine)
        => AssertCases("h.Held = \"5\": hi.Held = 5: hv.Held = 5: vn = 5: vt = \"5\": tx = \"5\": total = \"Total\": i = 5",
            [
                ("vn", "tx", true), ("vn", "h", false), ("vn", "h.V", true), ("vt", "i", true), ("vt", "hi", false), ("vt", "oi", false),
                ("vn", "Is >= tx", true), ("vn", "Is >= h", false), ("vn", "h To 9", false),
                ("i", "hv", true), ("total", "hv", false),
                ("oi", "h", false), ("oi", "tx", true), ("hi", "h", true), ("hv", "h", false),
            ], engine);
}
