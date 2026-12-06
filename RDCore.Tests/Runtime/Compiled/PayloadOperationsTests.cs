using RDCore.Runtime.Compiled;

namespace RDCore.Tests.Runtime.Compiled;

/// <summary>
/// <see cref="PayloadOperations.DeclinesOnlyOutOfRange"/>, which compiled code assigns a member's parameter by without the interpreter, against the
/// conversion it says of: <see cref="PayloadOperations.Convert"/>.
/// </summary>
[TestClass]
public sealed class PayloadOperationsTests
{
    [TestMethod]
    public void AConversionThatDeclinesOnlyOutOfRange_ConvertsAValueInRange()
    {
        // a value in the range of every kind, of each kind: a whole number, a Currency's ten-thousandths, a fraction of a Single or a Double that rounds, and
        // False, the Boolean every kind holds.
        var pairs = 0;
        foreach (var from in Enum.GetValues<ScalarKind>())
        {
            var integral = from switch
            {
                ScalarKind.Boolean => 0,
                ScalarKind.Currency => PayloadOperations.CurrencyScale,
                _ => 1L,
            };
            var floating = 1.5;
            foreach (var to in Enum.GetValues<ScalarKind>().Where(to => PayloadOperations.DeclinesOnlyOutOfRange(from, to)))
            {
                pairs++;
                Assert.AreNotEqual(PayloadStatus.Decline, PayloadOperations.Convert(from, integral, floating, to, out _, out _), $"{from} to {to}");
            }
        }

        Assert.IsGreaterThan(40, pairs);
    }
}
