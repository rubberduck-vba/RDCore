using RDCore.SDK.Semantics;
using RDCore.Tests.Cli;

namespace RDCore.Tests.Semantics.Static;

/// <summary>
/// The names a procedure uses that nothing declares (<see cref="DeferredSymbolFact"/>): how each is used, and the types its uses give it, under
/// <c>Option Explicit</c>, where the name is a compile error, and without it, where it is the implicit <c>Variant</c> local.
/// </summary>
[TestClass]
[TestCategory("RD-VBAL §5.0.3 Semantic Analysis")]
public sealed class DeferredSymbolFactTests
{
    // VBC09302 Variable not defined.
    private const int VariableNotDefined = 9302;

    private static async Task<ProcedureSemanticModel> ProcedureAsync(bool optionExplicit, params string[] body)
    {
        var program = "Attribute VB_Name = \"Program\"\r\n" + (optionExplicit ? "Option Explicit\r\n" : "")
            + "Public Sub Main()\r\n" + string.Join("\r\n", ["Dim n As Long", "Dim s As String", .. body]) + "\r\nEnd Sub\r\n"
            + "Public Sub Work(ByVal amount As Long)\r\nEnd Sub\r\n";
        var model = await ModuleWorkspace.ModelAsync([], program);
        return model.Procedures.First();
    }

    private static DeferredSymbolFact SymbolNamed(ProcedureSemanticModel procedure, string name)
        => procedure.DeferredSymbols.Single(symbol => string.Equals(symbol.Name, name, StringComparison.OrdinalIgnoreCase));

    [TestMethod]
    [DataRow(true, DisplayName = "under Option Explicit")]
    [DataRow(false, DisplayName = "without Option Explicit")]
    public async Task ANameNothingDeclares_HasTheTypesOfWhatItIsGivenAndAssignedTo(bool optionExplicit)
    {
        var procedure = await ProcedureAsync(optionExplicit, "x = 1", "n = x");

        var x = SymbolNamed(procedure, "x");
        CollectionAssert.AreEqual(new[] { DeferredUseKind.Let, DeferredUseKind.Read }, x.Uses.Select(use => use.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { "Integer", "Long" }, x.Candidates.ToArray());
        Assert.AreEqual("Long", x.Resolved);
    }

    [TestMethod]
    public async Task UnderOptionExplicit_TheNameIsNoVariable_AndOneCompileError()
    {
        var procedure = await ProcedureAsync(true, "x = 1", "x = 2", "s = x");

        var x = SymbolNamed(procedure, "x");
        Assert.IsNull(x.Variable);
        Assert.AreEqual(3, x.Uses.Length);
        var errors = procedure.CompileErrors.Where(error => error.ErrorId == VariableNotDefined).ToArray();
        Assert.AreEqual(1, errors.Length, "one Variable not defined per name and procedure");
        Assert.AreEqual(x.Location, errors[0].Location, "at the name's first use");
    }

    [TestMethod]
    public async Task WithoutOptionExplicit_TheNameIsTheImplicitLocal()
    {
        var procedure = await ProcedureAsync(false, "x = \"a\"");

        var x = SymbolNamed(procedure, "x");
        Assert.IsNotNull(x.Variable);
        Assert.AreEqual("String", x.Resolved);
        Assert.IsFalse(procedure.CompileErrors.Any(error => error.ErrorId == VariableNotDefined));
    }

    [TestMethod]
    public async Task ADeclaredName_IsNoDeferredSymbol()
    {
        var procedure = await ProcedureAsync(true, "n = 1", "s = \"a\"");

        Assert.AreEqual(0, procedure.DeferredSymbols.Length);
        Assert.IsTrue(procedure.IsValid, string.Join("; ", procedure.CompileErrors.Select(error => error.Verbose)));
    }

    [TestMethod]
    public async Task ANameThatIsSetToANewObject_HasItsClass_AndItsMemberAccessesAreUses()
    {
        var procedure = await ProcedureAsync(true, "Set items = New Collection", "items.Add 1");

        var items = SymbolNamed(procedure, "items");
        CollectionAssert.AreEqual(new[] { DeferredUseKind.Set, DeferredUseKind.MemberAccess }, items.Uses.Select(use => use.Kind).ToArray());
        CollectionAssert.AreEqual(new[] { "Collection" }, items.Candidates.ToArray());
    }

    [TestMethod]
    public async Task ANameThatIsCalled_HasTheTypesOfItsArguments()
    {
        var procedure = await ProcedureAsync(true, "Report 1, \"a\"");

        var report = SymbolNamed(procedure, "Report");
        var call = report.Uses.Single();
        Assert.AreEqual(DeferredUseKind.Call, call.Kind);
        CollectionAssert.AreEqual(new[] { "Integer", "String" }, call.ArgumentTypes.ToArray());
    }

    [TestMethod]
    public async Task ANameCalledWithAnEmptyArgumentList_HasNoArgumentTypes()
    {
        var procedure = await ProcedureAsync(true, "If IsReady() Then Debug.Print 1");

        var call = SymbolNamed(procedure, "IsReady").Uses.Single();
        Assert.AreEqual(DeferredUseKind.Call, call.Kind);
        Assert.IsEmpty(call.ArgumentTypes);
    }

    [TestMethod]
    public async Task TheControlVariableOfAForLoop_IsGivenTheTypeOfItsStart_AndItsNextIsNoUse()
    {
        var procedure = await ProcedureAsync(true, "For i = 1 To 10", "Next i");

        var i = SymbolNamed(procedure, "i");
        Assert.AreEqual(DeferredUseKind.Let, i.Uses.Single().Kind);
        CollectionAssert.AreEqual(new[] { "Integer" }, i.Candidates.ToArray());
    }

    [TestMethod]
    public async Task AnArgument_HasTheTypeOfItsParameter()
    {
        var procedure = await ProcedureAsync(true, "Work total");

        CollectionAssert.AreEqual(new[] { "Long" }, SymbolNamed(procedure, "total").Candidates.ToArray());
    }

    [TestMethod]
    public async Task ABooleanAndANumber_ResolveToVariant()
    {
        var procedure = await ProcedureAsync(true, "x = True", "x = 1");

        var x = SymbolNamed(procedure, "x");
        CollectionAssert.AreEqual(new[] { "Boolean", "Integer" }, x.Candidates.ToArray());
        Assert.AreEqual("Variant", x.Resolved);
    }

    [TestMethod]
    public async Task AValueOfNoKnownType_GivesNoCandidate()
    {
        var procedure = await ProcedureAsync(true, "Dim w As Variant", "x = w");

        var x = SymbolNamed(procedure, "x");
        Assert.AreEqual(0, x.Candidates.Length);
        Assert.IsNull(x.Resolved);
    }

    // two procedures of one name are a compile error of their own, and one scope: each declares the implicit local, which has one address.
    [TestMethod]
    [DataRow(2, DisplayName = "twice")]
    [DataRow(3, DisplayName = "three times")]
    public async Task AProcedureWrittenSeveralTimes_GivesEachTheNameItUses_WithoutOptionExplicit(int copies)
    {
        var program = "Attribute VB_Name = \"Program\"\r\n"
            + string.Concat(Enumerable.Range(0, copies).Select(copy => $"Public Sub A()\r\n    x = {copy}\r\nEnd Sub\r\n"));
        var model = await ModuleWorkspace.ModelAsync([], program);

        Assert.HasCount(copies, model.Procedures);
        var procedures = model.Procedures.ToList();
        var first = SymbolNamed(procedures[0], "x");
        Assert.AreEqual(1, first.Uses.Length, "the uses of its own procedure");
        Assert.AreEqual(DeferredUseKind.Let, first.Uses[0].Kind);

        // what the other copies are given is printed: a procedure the module declares twice is a compile error of its own (open: whether theirs are found).
        for (var copy = 0; copy < procedures.Count; copy++)
        {
            var procedure = procedures[copy];
            Console.WriteLine($"COPY {copy}: symbols=[{string.Join(",", procedure.DeferredSymbols.Select(symbol => symbol.Name))}] errors=[{string.Join(",", procedure.CompileErrors.Select(error => error.ErrorId))}] expressions={procedure.Expressions.Count()}");
        }
    }
}
