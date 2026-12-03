using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Values.Intrinsic;
using static RDCore.Tests.Runtime.StdLib.StdStringsTestHarness;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Runtime.StdLib;

/// <summary>
/// <strong>MS-VBAL §6.1.2.11.1.2 AscB</strong>: "the first eight bits (the first byte) of the implementation dependent character
/// encoding of the string" - UTF-16LE here, so the low byte of the first character.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 6.1.2.11.1.2 AscB")]
public sealed class AscBTests
{
    [TestMethod]
    [DataRow("A", (byte)65)]
    [DataRow("\u4142", (byte)66)]
    [DataRow("\u20AC", (byte)172)]
    [DataRow("\u012C", (byte)44, DisplayName = "Excel: oracle small-values S05, AscB(ChrW(300)) is 44")]
    public void AscB_IsTheFirstByte_LowByteFirst(string text, byte value)
        => Assert.AreEqual(value, ByteOf(Module().AscB(new VBStringValue(text))));

    [TestMethod]
    public void AscB_OfAStringOfOneByte_IsThatByte()
        => Assert.AreEqual((byte)200, ByteOf(Module().AscB(Bytes(200))));

    // Excel: oracle small-values S05 (TypeName(AscB("A")) is Byte, AscW and Asc stay Integer); vb6.exe: parity-029 small-misc.
    [TestMethod]
    public void AscB_IsAByte_WhereAscAndAscWAreIntegers()
        => CollectionAssert.AreEqual(new[] { "Byte", "Integer", "Integer", "Byte" },
            Run("Debug.Print TypeName(AscB(\"A\"))", "Debug.Print TypeName(AscW(\"A\"))",
                "Debug.Print TypeName(Asc(\"A\"))", "Debug.Print TypeName(AscB(ChrB(65)))"));

    [TestMethod]
    public void AscB_OfAZeroLengthString_IsError5()
    {
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, ErrorOf(Module().AscB(new VBStringValue(string.Empty))));
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, ErrorOf(Module().AscB(VBStringValue.VBNullString)));
    }

    [TestMethod]
    public void AscB_FromSource()
    {
        Assert.AreEqual("200", Run("Debug.Print AscB(ChrB(200))").Single());
        // a String nothing has assigned is vbNullString, and reaches the member as one.
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidProcedureCallOrArgument, RunToError("Debug.Print AscB(S)"));
        Assert.AreEqual((int)VBRuntimeErrorId.InvalidUseOfNull, RunToError("Debug.Print AscB(Null)"));
    }
}
