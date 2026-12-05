using static RDCore.Tests.Cli.CompiledDirectCallTests;
using static RDCore.Tests.Cli.CompiledErrorHandlingTests;

namespace RDCore.Tests.Cli;

/// <summary>
/// A <c>Variant</c> that holds a <c>Currency</c>, made a <c>Double</c> or a <c>Single</c> in compiled code: the nearest one to the decimal number it is,
/// rounded once (MS-VBAL §5.5.1.2.1), as the interpreter makes it.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2.1 Let-coercion between numeric types")]
public sealed class CompiledVariantCurrencyTests
{
    // a Currency assigned to a Double, and multiplied by a Double, which is done in Double (MS-VBAL §5.6.9.3): 2.25 * 10 + 2.25 * 0.5 = 23.625. Compiled
    // code makes each Currency a Double itself: no recovery.
    [TestMethod]
    public async Task AVariantHoldingACurrency_IsMadeADoubleByCompiledCode()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Converted()",
            "End Sub",
            "Private Function Converted() As Double",
            "    Dim V As Variant, W As Variant",
            "    V = CCur(2.25)",
            "    Converted = V",
            "    W = V * 0.5",
            "    Converted = Converted * 10 + W",
            "End Function"), "Converted", 0, expected: "| 23.625 |");

    // 75299393168858.7426 is 75299393168858.75 as a Double, the nearest one; its ten-thousandths made a Double, then divided by 10,000, would be
    // 75299393168858.734375. The same, negative.
    [TestMethod]
    public async Task ACurrencyMadeADouble_IsTheNearestDouble()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Doubled(CCur(\"75299393168858.7426\")) - 75299393168858#; Doubled(CCur(\"-75299393168858.7426\")) + 75299393168858#",
            "End Sub",
            "Private Function Doubled(ByVal C As Currency) As Double",
            "    Dim V As Variant",
            "    V = C",
            "    Doubled = V",
            "End Function"), "Doubled", 0, expected: "| 0.75 -0.75 |");

    // 2^48 + 2^24 + 0.0001 is just past halfway between the Singles 2^48 and 2^48 + 2^25, so the nearest Single is 2^48 + 2^25; made the nearest
    // Double first, it would be the halfway point, and a tie goes to 2^48, the even one. The same, negative.
    [TestMethod]
    public async Task ACurrencyMadeASingle_IsTheNearestSingle()
        => await AssertAlikeAsync(Program(
            "Public Sub Main()",
            "    Debug.Print Singled(CCur(\"281474993487872.0001\")) - 281474976710656#; Singled(CCur(\"-281474993487872.0001\")) + 281474976710656#",
            "End Sub",
            "Private Function Singled(ByVal C As Currency) As Single",
            "    Dim V As Variant",
            "    V = C",
            "    Singled = V",
            "End Function"), "Singled", 0, expected: "| 33554432 -33554432 |");
}
