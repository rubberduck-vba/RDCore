using RDCore.Runtime.LanguageCore.Flow;
using RDCore.SDK.Model;
using RDCore.SDK.Model.Symbols.Abstract;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;

namespace RDCore.Tests.Semantics.Flow;

/// <summary>
/// The one type a read of a <c>Variant</c> local is taken to have, where the values that reach it are declared under both names of one type
/// (<strong>MS-VBAL §2.2</strong>): the one that says <c>LongPtr</c>, whichever is written first.
/// </summary>
[TestClass]
public sealed class VariantSubtypeAnalysisTests
{
    private static VBType ReadOfV(string first, string second)
    {
        var analyzed = FlowFixture.Analyze($"""
            Dim c As Boolean, p As LongPtr, own As LongLong, pointers() As LongPtr, others() As LongLong, numbers() As Integer, v As Variant, w As Variant
            If c Then v = {first} Else v = {second}
            w = v
            """);
        return VariantSubtypeAnalysis.Of(analyzed.Model, analyzed.Instructions, analyzed.Scopes, new HashSet<SemanticId> { analyzed.Variable("v") })
            .ReadSubtypes.Values.Single();
    }

    [TestMethod]
    [DataRow("p", "own", DisplayName = "a LongPtr, then a LongLong")]
    [DataRow("own", "p", DisplayName = "a LongLong, then a LongPtr")]
    [DataRow("pointers", "others", DisplayName = "an array of LongPtr, then one of LongLong")]
    [DataRow("others", "pointers", DisplayName = "an array of LongLong, then one of LongPtr")]
    public void ALongPtrAndTheTypeItIsAnAliasOf_AreReadAsLongPtr(string first, string second)
        => Assert.AreEqual((bool?)true, DeclaredTypeKinds.IsLongPtr(ReadOfV(first, second)));

    // two arrays have one name whatever their elements are: the first does not become an array of LongPtr by the second.
    [TestMethod]
    public void AnArrayOfAnotherType_IsNotReadAsAnArrayOfLongPtr()
        => Assert.AreNotEqual((bool?)true, DeclaredTypeKinds.IsLongPtr(ReadOfV("numbers", "pointers")));

    [TestMethod]
    public void ALongLongAlone_IsReadAsLongLong()
    {
        var read = ReadOfV("own", "own");

        Assert.AreEqual(VBLongLongType.TypeInfo, read);
        Assert.IsFalse(read.IsLongPtr);
    }
}
