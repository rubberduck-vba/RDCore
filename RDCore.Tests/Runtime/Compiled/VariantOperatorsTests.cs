using RDCore.Runtime.Compiled;

namespace RDCore.Tests.Runtime.Compiled;

/// <summary>
/// <see cref="VariantOperators"/>, the one table of the operators compiled code applies and their tokens: each token names its operator, and the comparison
/// and the logical operator an operator is are found by its place in <see cref="VariantOperator"/>, which <see cref="ComparisonOperator"/> and
/// <see cref="LogicalOperator"/> list in the same order.
/// </summary>
[TestClass]
public sealed class VariantOperatorsTests
{
    [TestMethod]
    public void TheTokenOfEachOperator_NamesIt()
    {
        foreach (var @operator in Enum.GetValues<VariantOperator>())
        {
            Assert.AreEqual(@operator, VariantOperators.Of(VariantOperators.TokenOf(@operator)), @operator.ToString());
        }
    }

    [TestMethod]
    public void EachComparison_IsTheOperatorOfItsName_AndItsTokensComparison()
    {
        foreach (var comparison in Enum.GetValues<ComparisonOperator>())
        {
            var @operator = VariantOperators.OperatorOf(comparison);
            Assert.AreEqual(comparison.ToString(), @operator.ToString());
            Assert.IsTrue(VariantOperators.IsComparison(@operator), comparison.ToString());
            Assert.AreEqual(comparison, VariantOperators.ComparisonOf(@operator));
            Assert.AreEqual(comparison, VariantOperators.ComparisonOf(VariantOperators.TokenOf(@operator)));
        }
    }

    [TestMethod]
    public void EachLogicalOperator_IsTheOperatorOfItsName_AndItsTokensLogicalOperator()
    {
        var logical = Enum.GetValues<VariantOperator>().Where(VariantOperators.IsLogical).ToArray();
        CollectionAssert.AreEqual(Enum.GetNames<LogicalOperator>(), logical.Select(@operator => @operator.ToString()).ToArray());
        foreach (var @operator in logical)
        {
            Assert.AreEqual(@operator.ToString(), VariantOperators.LogicalOf(@operator).ToString());
            Assert.AreEqual(VariantOperators.LogicalOf(@operator), VariantOperators.LogicalOf(VariantOperators.TokenOf(@operator)));
        }
    }

    [TestMethod]
    public void AnArithmeticOperator_IsNeitherAComparisonNorALogicalOperator()
    {
        foreach (var @operator in new[]
                 {
                     VariantOperator.Add, VariantOperator.Subtract, VariantOperator.Multiply, VariantOperator.Divide, VariantOperator.IntegerDivide,
                     VariantOperator.Modulo,
                 })
        {
            Assert.IsNull(VariantOperators.ComparisonOf(VariantOperators.TokenOf(@operator)), @operator.ToString());
            Assert.IsNull(VariantOperators.LogicalOf(VariantOperators.TokenOf(@operator)), @operator.ToString());
        }
    }
}
