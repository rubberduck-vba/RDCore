using System.Diagnostics;
using System.Runtime.CompilerServices;
using RDCore.Runtime.LanguageCore.Binding;

namespace RDCore.Tests.Semantics.Static;

[TestClass]
public sealed class BoundNodeOperandsTests
{
    // a kind of node ArgumentOrder does not list would have the calls in it made in the order they are written, and nothing would say so.
    [TestMethod]
    public void TheOperandsOfEveryKindOfNode_AreKnown()
    {
        var kinds = typeof(BoundNode).Assembly.GetTypes().Where(static type => type is { IsAbstract: false } && type.IsSubclassOf(typeof(BoundNode))).ToList();

        CollectionAssert.Contains(kinds, typeof(BoundBinary));
        Assert.AreEqual("", string.Join(", ", kinds.Where(static kind => !IsKnown(kind)).Select(static kind => kind.Name)));
    }

    private static bool IsKnown(Type kind)
    {
        try
        {
            _ = ArgumentOrder.ContainsNew((BoundNode)RuntimeHelpers.GetUninitializedObject(kind));
            return true;
        }
        catch (UnreachableException)
        {
            return false;
        }
        catch (NullReferenceException)
        {
            // its operands are asked for: this one has none.
            return true;
        }
    }
}
