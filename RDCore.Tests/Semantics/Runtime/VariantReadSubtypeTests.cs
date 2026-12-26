using RDCore.SDK.Model.Types;
using RDCore.SDK.Model.Types.Abstract;
using RDCore.SDK.Semantics;
using RDCore.SDK.Semantics.Facts;
using RDCore.SDK.Semantics.Flow;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Runtime;

/// <summary>
/// The subtypes a <c>Variant</c> local may hold: at each read, those of the writes that reach it along the code paths (<see cref="VariantReadFact"/>), and
/// those its writes give it (<see cref="DeclarationFact.AssignedSubtypes"/>). The evaluation of the module follows no path, and states of a read the subtype
/// that reaches it, never the one the last write it evaluated left.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class VariantReadSubtypeTests
{
    private static readonly string[] Declared = ["Dim v As Variant", "Dim c As Boolean", "Dim n As Long", "Dim s As String", "Dim items As Collection"];

    private static async Task<ModuleSemanticModel> ModelAsync(params string[] body)
    {
        var program = $"Attribute VB_Name = \"Program\"\r\nOption Explicit\r\nPublic Sub Main()\r\n"
            + $"{string.Join("\r\n", [.. Declared, .. body])}\r\nEnd Sub\r\n";
        var model = await ModuleWorkspace.ModelAsync([], program);
        Assert.IsTrue(model.IsValid, string.Join("; ", model.CompileErrors.Select(error => error.Verbose)));
        Assert.IsNotNull(model.Procedures.Single().Runtime, "the module was loaded, so its code was evaluated");
        return model;
    }

    // n = v: the one assignment to the Long, which reads v.
    private static ConversionFact ReadIntoLong(ModuleSemanticModel model)
        => model.Procedures.Single().Runtime!.Conversions
            .Single(conversion => conversion.Site == ConversionSite.Assignment && conversion.Destination == VBLongType.TypeInfo);

    // the read of v in n = v: the last read of v the procedure states.
    private static VariantReadFact ReadOfV(ModuleSemanticModel model)
        => model.Procedures.Single().VariantReads.Last(read => read.Name == "v");

    private static VariantSubtypes? AssignedToV(ModuleSemanticModel model)
        => model.Declarations.Single(declaration => declaration.Name == "v").AssignedSubtypes;

    [TestMethod]
    public async Task AReadThatEitherBranchReaches_HasBothSubtypes_WhicheverBranchIsWrittenFirst()
    {
        var written = await ModelAsync("If c Then v = 1 Else v = \"a\"", "n = v");
        var swapped = await ModelAsync("If c Then v = \"a\" Else v = 1", "n = v");

        Assert.AreEqual(VariantSubtypes.Of(["Integer", "String"], isComplete: true, is64Bit: null), ReadOfV(written).Subtypes);
        Assert.AreEqual(ReadOfV(written).Subtypes, ReadOfV(swapped).Subtypes);
    }

    [TestMethod]
    public async Task TheEvaluation_StatesTheSameConversionOfARead_WhicheverBranchIsWrittenFirst()
    {
        // the evaluation of the If evaluates both assignments, and v holds what the second left: "a" written one way, 1 the other.
        var written = ReadIntoLong(await ModelAsync("If c Then v = 1 Else v = \"a\"", "n = v"));
        var swapped = ReadIntoLong(await ModelAsync("If c Then v = \"a\" Else v = 1", "n = v"));

        Assert.AreEqual(written.Source, swapped.Source, "the read may find either subtype, whatever order the branches are written in");
        Assert.AreNotEqual(VBStringType.TypeInfo, written.Source);
        Assert.AreNotEqual(VBIntegerType.TypeInfo, swapped.Source);
        Assert.AreEqual(written.Flags, swapped.Flags);
    }

    [TestMethod]
    public async Task AReadThatOneSubtypeReaches_IsStatedWithThatSubtype()
    {
        var model = await ModelAsync("If c Then v = 1 Else v = 2", "n = v");

        Assert.AreEqual("Integer", ReadOfV(model).Subtypes.OnlySubtype);
        Assert.AreEqual(VBIntegerType.TypeInfo, ReadIntoLong(model).Source);
    }

    [TestMethod]
    public async Task AReadInACaseClause_IsStatedWithTheSubtypeThatReachesIt()
    {
        var model = await ModelAsync("v = 1", "Select Case n", "Case v", "    n = 2", "End Select");

        Assert.AreEqual("Integer", model.Procedures.Single().VariantReads.SingleOrDefault(read => read.Name == "v")?.Subtypes.OnlySubtype);
    }

    [TestMethod]
    public async Task AReadThatOneSubtypeReaches_HasIt_WhenTheLastWriteEvaluatedIsOfAnother()
    {
        // the jump passes over v = "a", which the evaluation evaluates all the same: only v = 1 reaches the read.
        var model = await ModelAsync("v = 1", "GoTo Done", "v = \"a\"", "Done:", "n = v");

        Assert.AreEqual("Integer", ReadOfV(model).Subtypes.OnlySubtype);
        Assert.AreEqual(VBIntegerType.TypeInfo, ReadIntoLong(model).Source);
    }

    [TestMethod]
    public async Task AReadTheInitialValueMayReach_HasEmptyAmongItsSubtypes()
    {
        var model = await ModelAsync("If c Then v = 1", "n = v");

        Assert.AreEqual(VariantSubtypes.Of(["Empty", "Integer"], isComplete: true, is64Bit: null), ReadOfV(model).Subtypes);
        Assert.AreNotEqual(VBIntegerType.TypeInfo, ReadIntoLong(model).Source, "the read may find the Empty the variable starts as");
    }

    [TestMethod]
    public async Task AReadAfterALoopThatMayRunNoTime_HasTheSubtypesFromBeforeAndInsideIt()
    {
        var model = await ModelAsync("v = 1", "Do While c", "    v = \"a\"", "Loop", "n = v");

        Assert.AreEqual(VariantSubtypes.Of(["Integer", "String"], isComplete: true, is64Bit: null), ReadOfV(model).Subtypes);
    }

    [TestMethod]
    public async Task AWriteOfAValueWhoseSubtypeIsNotKnown_LeavesTheSubtypesIncomplete()
    {
        var model = await ModelAsync("v = items(1)", "n = v");

        Assert.IsFalse(ReadOfV(model).Subtypes.IsComplete);
        Assert.IsNull(ReadOfV(model).Subtypes.OnlySubtype);
        Assert.IsFalse(AssignedToV(model)!.IsComplete);
    }

    // what a value that is declared Variant is made of says what it is.
    [TestMethod]
    [DataRow("Dim w As Variant ;; w = \"a\" ;; v = w", "String", DisplayName = "a copy")]
    [DataRow("Dim w As Variant ;; w = \"a\" ;; v = w + s", "String", DisplayName = "two texts joined")]
    [DataRow("v = 1 ;; v = v + 1", null, DisplayName = "a sum, which widens when it overflows")]
    [DataRow("v = items", null, DisplayName = "an object without Set, whose default value is given")]
    [DataRow("v = 1 ;; On Error GoTo Failed ;; n = 1 / n ;; Done: ;; GoTo Last ;; Failed: ;; Resume Done ;; Last:", "Integer", DisplayName = "a procedure with a Resume")]
    public async Task AWrite_HasTheSubtypeOfWhatItsValueIsMadeOf(string body, string? subtype)
    {
        var model = await ModelAsync([.. body.Split(" ;; "), "n = v"]);

        Assert.AreEqual(subtype, ReadOfV(model).Subtypes.OnlySubtype);
        Assert.AreEqual(subtype is not null, ReadOfV(model).Subtypes.IsComplete);
    }

    [TestMethod]
    public async Task AReadAfterAnAssignmentTheEvaluationCannotCompute_HasTheSubtypeItGives()
    {
        // CDbl("") fails in the evaluation, which has no text to convert, and v keeps its "a" there.
        var model = await ModelAsync("v = \"a\"", "v = CDbl(s)", "n = v");

        Assert.AreEqual(VBDoubleType.TypeInfo, ReadIntoLong(model).Source);
    }

    [TestMethod]
    public async Task TheSubtypesTheWritesGiveTheVariable_AreStatedWithItsDeclaration()
    {
        var model = await ModelAsync("If c Then v = 1 Else v = \"a\"", "v = #1/1/2000#");

        Assert.AreEqual(VariantSubtypes.Of(["Date", "Integer", "String"], isComplete: true, is64Bit: null), AssignedToV(model));
    }

    [TestMethod]
    public async Task ALocalThatIsNotAVariant_HasNoSubtypesStated()
    {
        var model = await ModelAsync("n = 1");

        Assert.IsNull(model.Declarations.Single(declaration => declaration.Name == "n").AssignedSubtypes);
        Assert.IsFalse(model.Procedures.Single().VariantReads.Any(read => read.Name == "n"));
    }
}
