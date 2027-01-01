using RDCore.Runtime.Execution.External.Automation;
using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Runtime;
using System.Runtime.InteropServices;

namespace RDCore.Tests.Runtime.Execution;

/// <summary>
/// The values a program gives an object that is not written in RD-VBA, let-coerced to the type the object needs.
/// </summary>
[TestClass]
[TestCategory("MS-VBAL 5.5.1.2 Let-coercion (runtime)")]
public sealed class AutomationLetCoercionTests
{
    private static readonly DateTime Day = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

    private static (int Error, object? Value) Coerced(object? value, VBType type, RegionalSettings? regional = null)
        => (new AutomationLetCoercion(regional ?? RegionalSettings.Default).LetCoerce(value, type, out var result), result);

    [TestMethod]
    public void AValue_IsTheOneAnAssignmentMakes()
    {
        (object? Given, VBType Type, object Expected)[] rows =
        [
            (Day, VBStringType.TypeInfo, "1/1/2000"),
            (0.1 + 0.2, VBStringType.TypeInfo, "0.3"),
            (0.1f, VBStringType.TypeInfo, "0.1"),
            (true, VBStringType.TypeInfo, "True"),
            (null, VBStringType.TypeInfo, ""),
            (new byte[] { 65, 0, 66, 0 }, VBStringType.TypeInfo, "AB"),
            ("&H10", VBSingleType.TypeInfo, 16f),
            ("1.5", VBIntegerType.TypeInfo, (short)2),
            (2.5, VBLongType.TypeInfo, 2),
            (Day, VBSingleType.TypeInfo, 36526f),
            (null, VBLongType.TypeInfo, 0),
            ("7", VBBooleanType.TypeInfo, true),
            (36526, VBDateType.TypeInfo, Day),
        ];

        foreach (var (given, type, expected) in rows)
        {
            Assert.AreEqual((0, expected), Coerced(given, type), $"{given ?? "Empty"} as {type.Name}");
        }
    }

    [TestMethod]
    public void AValueTheTypeDoesNotTake_IsTheErrorTheAssignmentRaises()
    {
        (object? Given, VBType Type, int Error)[] rows =
        [
            (1E+39, VBSingleType.TypeInfo, 6),
            (70000, VBIntegerType.TypeInfo, 6),
            ("x", VBLongType.TypeInfo, 13),
            ("NaN", VBDoubleType.TypeInfo, 13),
            (" True ", VBBooleanType.TypeInfo, 13),
            (2958466d, VBDateType.TypeInfo, 13),
            (new[] { 1 }, VBLongType.TypeInfo, 13),
            (new ErrorWrapper(unchecked((int)0x800A07D7)), VBStringType.TypeInfo, 13),
            (new object(), VBStringType.TypeInfo, 13),
            (DBNull.Value, VBStringType.TypeInfo, 94),
            (DBNull.Value, VBLongType.TypeInfo, 94),
        ];

        foreach (var (given, type, error) in rows)
        {
            Assert.AreEqual((error, (object?)null), Coerced(given, type), $"{given} as {type.Name}");
        }
    }

    [TestMethod]
    public void AText_IsReadAndWritten_ByTheProgramsRegionalSettings()
    {
        var comma = new RegionalSettings(",", ".", "$", 2049);

        Assert.AreEqual((0, (object)"1,5"), Coerced(1.5, VBStringType.TypeInfo, comma));
        Assert.AreEqual((0, (object)1.5), Coerced("1,5", VBDoubleType.TypeInfo, comma));
    }

    [TestMethod]
    public void ATypeThatIsNoneOfTheContracts_IsTheCallersDefect()
        => Assert.ThrowsExactly<ArgumentException>(() => Coerced(1, VBVariantType.TypeInfo));
}
