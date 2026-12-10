using static RDCore.Tests.Runtime.StdLib.Information.InformationWorkspace;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// <strong>MS-VBAL §6.1.2.11.1.22</strong> <c>Len</c> and <c>LenB</c> of an object are those of its value (<strong>§5.6.2.2</strong>) read as the text
/// a string expression is: a default member that returns the Long 42 has a <c>Len</c> of 2 and a <c>LenB</c> of 4, the 2 characters of "42" and their
/// 4 bytes, and not the 4 bytes of a Long. An object with no default member is error 438. Each value is what MS-VBA printed for the same source, run in
/// Excel (64-bit, en-US).
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.22 Len / LenB")]
public sealed class LenOfObjectTests
{
    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("DfltNum", "2", "4")]
    [DataRow("DfltDbl", "3", "6")]
    [DataRow("DfltStr", "4", "8")]
    public async Task AnObjectVariable_IsTheLengthOfItsDefaultValuesText(string cls, string length, string byteLength)
        => CollectionAssert.AreEqual(new[] { length, byteLength },
            await Run(string.Empty, "Dim o As Object", $"Set o = New {cls}", "Debug.Print Len(o)", "Debug.Print LenB(o)"));

    [TestMethod]
    [DataRow("DfltNum", "2", "4")]
    [DataRow("DfltStr", "4", "8")]
    // MS-VBA returns a corrupt Variant for a Variant that holds an object: RD-VBA has it as the same object in an Object variable.
    public async Task AVariantHoldingAnObject_IsTheSameAsAnObjectVariable(string cls, string length, string byteLength)
        => CollectionAssert.AreEqual(new[] { length, byteLength },
            await Run(string.Empty, "Dim v As Variant", $"Set v = New {cls}", "Debug.Print Len(v)", "Debug.Print LenB(v)"));

    [TestMethod]
    [Ignore("MS-VBA returns a corrupt Variant: Len and LenB of a Variant holding an object raise 458 in Excel, "
        + "and VarType(Len(v)) is the default value's")]
    public Task AVariantHoldingAnObject_IsMsVbasCorruptVariant() => Task.CompletedTask;

    [TestMethod]
    [TestCategory(TestCategories.Slow)]
    [DataRow("Object")]
    [DataRow("Variant")]
    public async Task AnObjectWithNoDefaultMember_IsError438(string declared)
        => CollectionAssert.AreEqual(new[] { "438", "438" },
            await Run(string.Empty, $"Dim o As {declared}", "Set o = New Class1", "On Error Resume Next",
                "Dim n As Long", "n = Len(o)", "Debug.Print Err.Number", "Err.Clear", "n = LenB(o)", "Debug.Print Err.Number"));
}
