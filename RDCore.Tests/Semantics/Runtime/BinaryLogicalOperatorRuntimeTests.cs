using RDCore.Runtime.Semantics.Operators.Logical;
using RDCore.SDK.Model.Errors;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Values.Abstract;
using RDCore.SDK.Model.Values.Intrinsic;
using RDCore.SDK.Runtime.Shared;
using RDCore.Runtime.LanguageCore.Errors;

namespace RDCore.Tests.Semantics.Runtime;

/// <summary>
/// Characterization matrix for binary logical/bitwise operator runtime semantics: the bitwise result
/// is computed in the effective integral type's own CLR representation (RD-VBAL §5.0.2.1).
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.2.1 Operator Evaluation")]
public sealed class BinaryLogicalOperatorRuntimeTests : OperatorLogicalRuntimeSemanticsTests
{
    private BinaryAndLogicalOperatorRuntimeSemantics And() => new(FakeProvider(), Formatter());
    private BinaryOrLogicalOperatorRuntimeSemantics Or() => new(FakeProvider(), Formatter());
    private BinaryXorLogicalOperatorRuntimeSemantics Xor() => new(FakeProvider(), Formatter());
    private BinaryEqvLogicalOperatorRuntimeSemantics Eqv() => new(FakeProvider(), Formatter());
    private BinaryImpLogicalOperatorRuntimeSemantics Imp() => new(FakeProvider(), Formatter());

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_Long()
        => AssertResult<VBLongValue>(Evaluate(And(), new VBLongValue(12), new VBLongValue(10)), 8);

    [TestMethod]
    [TestCategory("RD-VBAL §5.0.2.1 Operator Evaluation")]
    public void And_OperandLetCoercionOverflows_SurfacesTheOverflowError()
    {
        // Double,Double resolves an effective type of Long (MS-VBAL 5.6.9.8); the base pipeline's
        // operand-validation step must then let-coerce each Double operand to Long, and double.MaxValue
        // genuinely overflows Long. This must surface as the coercion's own Overflow error rather than
        // silently dropping the operand and crashing EvaluateExpressionResult with an out-of-range index.
        var op = new BinaryAndLogicalOperatorRuntimeSemantics(RealCoercionProvider(), Formatter());
        AssertError(Evaluate(op, new VBDoubleValue(double.MaxValue), new VBDoubleValue(1)), VBRuntimeErrorId.Overflow);
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_Integer_StaysInteger()
        => AssertResult<VBIntegerValue>(Evaluate(And(), new VBIntegerValue(12), new VBIntegerValue(10)), (short)8);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_LongLong()
        => AssertResult<VBLongLongValue>(Evaluate(And(), new VBLongLongValue(12), new VBLongLongValue(10)), 8L);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_Boolean()
        => AssertResult<VBBooleanValue>(Evaluate(And(), new VBBooleanValue(true), new VBBooleanValue(false)), false);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.3 Binary 'Or' Operator")]
    public void Or_Long()
        => AssertResult<VBLongValue>(Evaluate(Or(), new VBLongValue(12), new VBLongValue(10)), 14);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.3 Binary 'Or' Operator")]
    public void Or_Boolean()
        => AssertResult<VBBooleanValue>(Evaluate(Or(), new VBBooleanValue(true), new VBBooleanValue(false)), true);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.4 Binary 'Xor' Operator")]
    public void Xor_Long()
        => AssertResult<VBLongValue>(Evaluate(Xor(), new VBLongValue(12), new VBLongValue(10)), 6);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.4 Binary 'Xor' Operator")]
    public void Xor_Boolean_SameOperands_IsFalse()
        => AssertResult<VBBooleanValue>(Evaluate(Xor(), new VBBooleanValue(true), new VBBooleanValue(true)), false);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.5 Binary 'Eqv' Operator")]
    public void Eqv_Long()
        => AssertResult<VBLongValue>(Evaluate(Eqv(), new VBLongValue(12), new VBLongValue(10)), -7);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.5 Binary 'Eqv' Operator")]
    public void Eqv_Boolean_SameOperands_IsTrue()
        => AssertResult<VBBooleanValue>(Evaluate(Eqv(), new VBBooleanValue(true), new VBBooleanValue(true)), true);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_Long()
        => AssertResult<VBLongValue>(Evaluate(Imp(), new VBLongValue(12), new VBLongValue(10)), -5);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_Boolean_TrueImpliesFalse_IsFalse()
        => AssertResult<VBBooleanValue>(Evaluate(Imp(), new VBBooleanValue(true), new VBBooleanValue(false)), false);

    // Null-propagation matrix (MS-VBAL §5.6.9.8.2-.6): each operator's own table, not a generic
    // three-valued-logic rule — And/Xor/Eqv/Imp genuinely differ in which side "absorbs".

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_ZeroAndNull_IsZero()
        => AssertResult<VBLongValue>(Evaluate(And(), new VBLongValue(0), VBNullValue.Null), 0);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_NonZeroAndNull_IsNull()
        => AssertIsNull(Evaluate(And(), new VBLongValue(12), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_NullAndZero_IsZero()
        => AssertResult<VBLongValue>(Evaluate(And(), VBNullValue.Null, new VBLongValue(0)), 0);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_NullAndNonZero_IsNull()
        => AssertIsNull(Evaluate(And(), VBNullValue.Null, new VBLongValue(12)));

    // Boolean+Null: same three-valued-logic tables as the integral case (MS-VBAL 5.6.9.8: Boolean
    // participates via its -1/0 representation, effective type stays Boolean).

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_FalseAndNull_IsFalse()
        => AssertResult<VBBooleanValue>(Evaluate(And(), new VBBooleanValue(false), VBNullValue.Null), false);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.2 Binary 'And' Operator")]
    public void And_TrueAndNull_IsNull()
        => AssertIsNull(Evaluate(And(), new VBBooleanValue(true), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.3 Binary 'Or' Operator")]
    public void Or_IntegralAndNull_ReturnsLeftOperandVerbatim()
        // a result with a bit set is the operand, whether or not all of its bits are.
        => AssertResult<VBLongValue>(Evaluate(Or(), new VBLongValue(5), VBNullValue.Null), 5);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.3 Binary 'Or' Operator")]
    public void Or_NullAndIntegral_ReturnsRightOperandVerbatim()
        => AssertResult<VBLongValue>(Evaluate(Or(), VBNullValue.Null, new VBLongValue(5)), 5);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.3 Binary 'Or' Operator")]
    public void Or_TrueAndNull_ReturnsLeftOperandVerbatim()
        => AssertResult<VBBooleanValue>(Evaluate(Or(), new VBBooleanValue(true), VBNullValue.Null), true);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.4 Binary 'Xor' Operator")]
    public void Xor_IntegralAndNull_IsNull()
        => AssertIsNull(Evaluate(Xor(), new VBLongValue(5), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.4 Binary 'Xor' Operator")]
    public void Xor_NullAndIntegral_IsNull()
        => AssertIsNull(Evaluate(Xor(), VBNullValue.Null, new VBLongValue(5)));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.4 Binary 'Xor' Operator")]
    public void Xor_BooleanAndNull_IsNull()
        => AssertIsNull(Evaluate(Xor(), new VBBooleanValue(true), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.5 Binary 'Eqv' Operator")]
    public void Eqv_IntegralAndNull_IsNull()
        => AssertIsNull(Evaluate(Eqv(), new VBLongValue(5), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.5 Binary 'Eqv' Operator")]
    public void Eqv_NullAndIntegral_IsNull()
        => AssertIsNull(Evaluate(Eqv(), VBNullValue.Null, new VBLongValue(5)));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.5 Binary 'Eqv' Operator")]
    public void Eqv_BooleanAndNull_IsNull()
        => AssertIsNull(Evaluate(Eqv(), new VBBooleanValue(true), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_NegativeOneAndNull_IsNull()
        => AssertIsNull(Evaluate(Imp(), new VBLongValue(-1), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_OtherThanNegativeOneAndNull_IsBitwiseImpOfLeftAndZero()
        // MS-VBAL: "Integral value other than -1, Null -> Bitwise Imp of left operand and 0". The
        // result's value type is the operation's effective type (Long for a Long,Null operand pair
        // — MS-VBAL 5.6.9.8), not hardcoded to Integer regardless of the operand's own width.
        => AssertResult<VBLongValue>(Evaluate(Imp(), new VBLongValue(5), VBNullValue.Null), ~5);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_NullAndNonZero_ReturnsRightOperandVerbatim()
        => AssertResult<VBLongValue>(Evaluate(Imp(), VBNullValue.Null, new VBLongValue(5)), 5);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_NullAndZero_IsNull()
        => AssertIsNull(Evaluate(Imp(), VBNullValue.Null, new VBLongValue(0)));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_TrueAndNull_IsNull()
        // True is -1 in its bitwise representation.
        => AssertIsNull(Evaluate(Imp(), new VBBooleanValue(true), VBNullValue.Null));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_FalseAndNull_IsBitwiseImpOfFalseAndZero_True()
        // False is 0 (other than -1): Bitwise Imp(0, 0) sets every bit, i.e. True.
        => AssertResult<VBBooleanValue>(Evaluate(Imp(), new VBBooleanValue(false), VBNullValue.Null), true);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_NullAndTrue_ReturnsRightOperandVerbatim()
        => AssertResult<VBBooleanValue>(Evaluate(Imp(), VBNullValue.Null, new VBBooleanValue(true)), true);

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_NullAndFalse_IsNull()
        => AssertIsNull(Evaluate(Imp(), VBNullValue.Null, new VBBooleanValue(false)));

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    [DataRow((byte)7, (byte)248)]
    [DataRow((byte)0, (byte)255)]
    public void Imp_ByteAndNull_IsTheBitwiseImpOfTheByteAnd0_AsAByte(byte operand, byte expected)
        // the bits of Not 7 in a Byte are 248, never the -8 of a wider integer.
        => AssertResult<VBByteValue>(Evaluate(Imp(), new VBByteValue(operand), VBNullValue.Null), expected);

    // Excel 16.0.20625: Or and Imp beside a Null give Null when no bit of the result is set.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.3 Binary 'Or' Operator")]
    public void Or_ZeroOfEachTypeAndNull_IsNull_OnEitherSide()
    {
        VBTypedValue[] zeros =
            [new VBByteValue(0), new VBBooleanValue(false), new VBIntegerValue(0), new VBLongValue(0), new VBLongLongValue(0)];
        foreach (var zero in zeros)
        {
            AssertIsNull(Evaluate(Or(), zero, VBNullValue.Null));
            AssertIsNull(Evaluate(Or(), VBNullValue.Null, zero));
        }
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8.6 Binary 'Imp' Operator")]
    public void Imp_ByteWithEveryBitSetAndNull_IsNull()
        => AssertIsNull(Evaluate(Imp(), new VBByteValue(255), VBNullValue.Null));

    // an operand that is not known assumes 0, which must not make the result a Null.
    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8 Logical Operators")]
    public void OrAndImp_OfAnUnknownOperandAndNull_AreNotNull()
    {
        var unknown = VBLongType.TypeInfo.CreateIndeterminateValue();
        foreach (var result in new[]
        {
            Evaluate(Or(), unknown, VBNullValue.Null), Evaluate(Or(), VBNullValue.Null, unknown),
            Evaluate(Imp(), unknown, VBNullValue.Null), Evaluate(Imp(), VBNullValue.Null, unknown),
        })
        {
            Assert.IsInstanceOfType<VBLongValue>(result.Result);
            Assert.IsTrue(result.Result!.IsIndeterminate);
        }
    }

    [TestMethod]
    [TestCategory("MS-VBAL 5.6.9.8 Logical Operators")]
    public void EachOperator_OfAVariantHoldingNull_AndNull_IsNull()
    {
        // two Null operands are Null whatever holds them: a Variant holding Null used to fall out of the Null effective type as an internal error.
        var held = new VBVariantValue(VBNullValue.Null);
        foreach (var op in new BinaryLogicalOperatorRuntimeSemantics[] { And(), Or(), Xor(), Eqv(), Imp() })
        {
            AssertIsNull(Evaluate(op, held, VBNullValue.Null));
            AssertIsNull(Evaluate(op, VBNullValue.Null, held));
            AssertIsNull(Evaluate(op, held, held));
        }
    }

    private static void AssertIsNull(RuntimeSemanticsEvaluationResult result)
    {
        Assert.IsNull(result.ErrorInfo);
        Assert.IsInstanceOfType<VBNullValue>(result.Result);
    }
}
